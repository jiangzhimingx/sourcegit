using System.Diagnostics;
using System.Security.Cryptography;
using SourceGit.Contracts;

namespace SourceGit.RemoteClient;

public sealed record SshOptions(string Host, bool Install = false, string ServerDirectory = null)
{
    public SshDiagnostics Diagnostics { get; init; } = new();
    public int? Port { get; init; }
    public string ServerFile { get; init; }
    public SshPassword Password { get; init; }

    private Process Start(string script)
    {
        var parts = Host?.Split('@');
        if (parts == null || parts.Length > 2 || Host.Length > 320 || Port is <= 0 or > 65535 ||
            parts.Any(x => x.Length == 0 || x[0] == '-' || x.Any(c => !char.IsAsciiLetterOrDigit(c) && !"._:-".Contains(c))))
            throw new RepositoryException("Enter a trusted SSH alias or user@host. Check the port and SSH configuration.");

        var start = new ProcessStartInfo("ssh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "-T", "-a", "-x", "-oClearAllForwardings=yes",
            "-oControlPath=none", "-oPermitLocalCommand=no", "-oStrictHostKeyChecking=yes", "-oConnectTimeout=15",
            "-oServerAliveInterval=15", "-oServerAliveCountMax=3" })
            start.ArgumentList.Add(arg);
        if (script == null || Password == null)
        {
            start.ArgumentList.Add("-oBatchMode=yes");
            if (Port.HasValue)
                start.ArgumentList.Add($"-p{Port.Value}");
        }
        else
        {
            Password.Configure(start);
        }
        if (script == null)
            start.ArgumentList.Add("-G");
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(Host);
        if (script != null)
            start.ArgumentList.Add("sh -c '" + script + "'");
        return Process.Start(start) ?? throw new IOException("Failed to start OpenSSH.");
    }

    internal static void Kill(Process process)
    {
        try { process.Kill(true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    internal static async Task<string> DrainAsync(StreamReader reader)
    {
        var text = new System.Text.StringBuilder();
        var buffer = new char[2048];
        while (await reader.ReadAsync(buffer).ConfigureAwait(false) is var n && n > 0)
            text.Append(buffer, 0, Math.Min(n, 4096 - text.Length));
        return text.ToString().Trim();
    }

    private Task<string> RunAsync(string script, Stream upload, CancellationToken ct)
    {
        var step = script == null ? "ssh.config" : upload != null ? "server.upload" :
            script.Contains("uname -sm", StringComparison.Ordinal) ? "ssh.probe" : "server.verify";
        return Diagnostics.TraceAsync(step, () => RunProcessAsync(script, upload, ct));
    }

    private async Task<string> RunProcessAsync(string script, Stream upload, CancellationToken ct)
    {
        using var process = Start(script);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(upload == null ? 30 : 180));
        using var stop = timeout.Token.Register(() => Kill(process));
        var output = DrainAsync(process.StandardOutput);
        var errors = DrainAsync(process.StandardError);
        try
        {
            if (upload != null)
                await upload.CopyToAsync(process.StandardInput.BaseStream, timeout.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException(errors.Result.Length > 0 ? errors.Result : "SSH server verification failed.");
            return output.Result;
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            var step = upload != null ? "uploading the server" : "checking the remote host";
            throw new TimeoutException($"SSH timed out while {step}.", e);
        }
        finally
        {
            if (!process.HasExited)
                Kill(process);
        }
    }

    public async Task<SshTarget> ResolveTargetAsync(CancellationToken ct)
    {
        // Resolve aliases locally before accessing the system keychain.
        var config = (await RunAsync(null, null, ct).ConfigureAwait(false)).Split('\n');
        string Get(string key) => config.FirstOrDefault(line => line.StartsWith(key + " ", StringComparison.Ordinal))?[(key.Length + 1)..].Trim();
        var user = Get("user");
        var name = Get("hostname");
        if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(name) || !int.TryParse(Get("port"), out var port) ||
            port is <= 0 or > 65535 || user.Any(char.IsControl) || name.Any(char.IsControl))
            throw new RepositoryException("Cannot resolve the SSH username, host and port.");
        return new(user, name, port);
    }

    public async Task<SshServerInfo> DetectAsync(CancellationToken ct)
    {
        const string probe = "export LC_ALL=C; uname -sm; getconf GNU_LIBC_VERSION 2>/dev/null || echo unknown-libc; git --version 2>/dev/null || echo missing-git";
        var platform = SshServerInfo.Parse(await RunAsync(probe, null, ct).ConfigureAwait(false));
        var server = platform with { Digest = ExpectedDigest(platform.Runtime) };
        if (server.Digest == null)
        {
            Diagnostics.Detected(server);
            return server;
        }
        var found = await RunAsync(server.Setup + $"if test -x \"$f\" && {server.Verify}; then echo ready; fi", null, ct).ConfigureAwait(false);
        server = server with { Installed = found == "ready" };
        Diagnostics.Detected(server);
        return server;
    }

    private string ExpectedDigest(string runtime)
    {
        // The desktop ships checksum manifests only. Never trust a checksum next to a user-selected file.
        using var manifest = ServerDirectory == null
            ? typeof(SshOptions).Assembly.GetManifestResourceStream($"server.{runtime}.sha256")
            : File.OpenRead(Path.Combine(ServerDirectory, runtime, "SHA256SUMS"));
        if (manifest == null)
            return null;
        using var reader = new StreamReader(manifest);
        var digest = reader.ReadLine()?.Split(' ')[0];
        if (digest?.Length != 64 || !digest.All(Uri.IsHexDigit))
            throw new RepositoryException("Invalid SSH server checksum manifest.");
        return digest.ToLowerInvariant();
    }

    // Only fixed scripts and a validated hex digest reach the remote shell.
    internal async Task<Process> ConnectAsync(CancellationToken ct)
    {
        var server = await DetectAsync(ct).ConfigureAwait(false);
        var digest = server.Digest;
        if (digest == null)
        {
            if (Install || !string.IsNullOrEmpty(ServerFile))
                throw new RepositoryException("This development build has no trusted server checksum. Install ~/.sourcegit-server/sourcegit-server manually.");
            return Start("exec \"$HOME/.sourcegit-server/sourcegit-server\" --stdio");
        }
        if (!server.Installed)
        {
            if (!Install || string.IsNullOrEmpty(ServerFile))
                throw new ServerRequiredException(server, Install);
            using var binary = File.OpenRead(ServerFile);
            if (binary.Length is <= 0 or > 64 * 1024 * 1024 ||
                Convert.ToHexStringLower(await SHA256.HashDataAsync(binary, ct).ConfigureAwait(false)) != digest)
                throw new IOException($"SHA-256 mismatch. Choose {server.FileName} from the matching SourceGit release.");
            binary.Position = 0;
            var install = server.Setup + "mkdir -p \"$d\"; t=$(mktemp \"$d/.install-XXXXXX\"); " +
                "trap \"rm -f \\\"\\$t\\\"\" EXIT; cat > \"$t\"; " +
                $"echo \"{digest}  $t\" | sha256sum --check --status; chmod 700 \"$t\"; mv -fT \"$t\" \"$f\"";
            await RunAsync(install, binary, ct).ConfigureAwait(false);
        }
        return Start(server.Setup + server.Verify + " || { echo \"Server checksum changed. Reconnect to verify it.\" >&2; exit 1; }; exec \"$f\" --stdio");
    }
}
