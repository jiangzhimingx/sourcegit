using System.Diagnostics;
using System.Security.Cryptography;
using SourceGit.Contracts;

namespace SourceGit.RemoteClient;

public sealed record SshOptions(string Host, bool Install = false, string ServerDirectory = null)
{
    internal Process Start(string script)
    {
        var parts = Host?.Split('@');
        if (parts == null || parts.Length > 2 || Host.Length > 320 ||
            parts.Any(x => x.Length == 0 || x[0] == '-' || x.Any(c => !char.IsAsciiLetterOrDigit(c) && !"._:-".Contains(c))))
            throw new RepositoryException("Enter a trusted SSH alias or user@host. Set the port and key in your SSH config.");

        var start = new ProcessStartInfo("ssh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[] { "-T", "-a", "-x", "-oBatchMode=yes", "-oClearAllForwardings=yes",
            "-oControlPath=none", "-oPermitLocalCommand=no", "-oStrictHostKeyChecking=yes", "-oConnectTimeout=15",
            "-oServerAliveInterval=15", "-oServerAliveCountMax=3", "--", Host, "sh -c '" + script + "'" })
            start.ArgumentList.Add(arg);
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

    private async Task<string> RunAsync(string script, Stream upload, CancellationToken ct)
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

    // Only fixed scripts and a locally computed hex digest reach the remote shell.
    internal async Task<Process> ConnectAsync(CancellationToken ct)
    {
        var platform = await RunAsync("uname -sm", null, ct).ConfigureAwait(false);
        var rid = platform switch
        {
            "Linux x86_64" => "linux-x64",
            "Linux aarch64" => "linux-arm64",
            _ => throw new RepositoryException("Expected a Linux x64 or arm64 host with a silent login shell.")
        };
        using var binary = ServerDirectory == null
            ? typeof(SshOptions).Assembly.GetManifestResourceStream($"server.{rid}")
            : File.OpenRead(Path.Combine(ServerDirectory, rid, "sourcegit-server"));
        if (binary == null)
        {
            if (Install)
                throw new RepositoryException("This build has no bundled server. Install ~/.sourcegit-server/sourcegit-server manually.");
            return Start("exec \"$HOME/.sourcegit-server/sourcegit-server\" --stdio");
        }
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(binary, ct).ConfigureAwait(false));
        var setup = $"set -eu; umask 077; d=\"$HOME/.sourcegit-server/bin/{digest}\"; f=\"$d/sourcegit-server\"; ";
        var verify = $"echo \"{digest}  $f\" | sha256sum --check --status";
        if (Install)
        {
            var found = await RunAsync(setup + $"if test -x \"$f\" && {verify}; then echo ready; fi", null, ct).ConfigureAwait(false);
            if (found != "ready")
            {
                binary.Position = 0;
                var install = setup + "mkdir -p \"$d\"; t=$(mktemp \"$d/.install-XXXXXX\"); " +
                    "trap \"rm -f \\\"\\$t\\\"\" EXIT; cat > \"$t\"; " +
                    $"echo \"{digest}  $t\" | sha256sum --check --status; chmod 700 \"$t\"; mv -fT \"$t\" \"$f\"";
                await RunAsync(install, binary, ct).ConfigureAwait(false);
            }
        }
        return Start(setup + verify + " || { echo \"Missing or invalid server. Enable server installation.\" >&2; exit 1; }; exec \"$f\" --stdio");
    }
}
