using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SourceGit.Contracts;

namespace SourceGit.Core;

// Arguments here are argv elements. A remote user can only select typed operations.
internal sealed partial class Git(string root, string executable = "git")
{
    public string TrustedDirectory { get; init; }
    public string ExplicitGitDirectory { get; init; }
    public RepositoryIdentity Identity { get; set; }
    public string Root { get; } = root;
    public static readonly UTF8Encoding Encoding = new(false, true);

    public async Task<string> RunAsync(string[] args, CancellationToken ct, string input = null,
        bool diffExit = false, bool write = false, Dictionary<string, string> environment = null)
    {
        var data = await ExecuteAsync(args, ct, input, diffExit, write, MediaLimits.Preview, environment);
        try { return (write ? System.Text.Encoding.UTF8 : Encoding).GetString(data.AsSpan()); }
        catch (DecoderFallbackException) { throw new RepositoryException("Non-UTF-8 data cannot be represented safely."); }
    }

    public async Task<byte[]> RunBytesAsync(string[] args, CancellationToken ct, int limit = MediaLimits.Preview, bool diffExit = false)
        => (await ExecuteAsync(args, ct, null, diffExit, false, limit)).ToArray();

    private async Task<ArraySegment<byte>> ExecuteAsync(string[] args, CancellationToken ct, string input,
        bool diffExit, bool write, int outputLimit, Dictionary<string, string> environment = null)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Root,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var key in start.Environment.Keys.Where(x => x.StartsWith("GIT_", StringComparison.Ordinal)).ToList())
            start.Environment.Remove(key);
        if (environment != null)
        {
            foreach (var (name, value) in environment)
                start.Environment[name] = value;
        }
        start.Environment.Remove("SSH_ASKPASS");
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment.TryAdd("GIT_EDITOR", write && args.Contains("--continue") ? "true" : "false");
        start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["LC_ALL"] = "C";
        if (executable == "git")
        {
            start.ArgumentList.Add("--no-pager");
            start.ArgumentList.Add("--literal-pathspecs");
            if (TrustedDirectory != null)
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("safe.directory=" + TrustedDirectory);
                if (ExplicitGitDirectory != null)
                {
                    start.ArgumentList.Add("--git-dir=" + ExplicitGitDirectory);
                    if (ExplicitGitDirectory != TrustedDirectory)
                        start.ArgumentList.Add("--work-tree=" + TrustedDirectory);
                }
            }
        }
        else if (write && args.Length == 1)
        {
            // Server-provisioned action. ProcessStartInfo parses the arguments
            // like the native desktop command runner, without invoking a shell.
            start.Arguments = args[0];
            args = [];
        }
        else
        {
            throw new RepositoryException("Invalid custom action.");
        }
        if (!write)
        {
            start.ArgumentList.Add("--no-optional-locks");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("core.fsmonitor=false");
        }
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        Identity?.Verify();
        using var proc = Process.Start(start) ?? throw new RepositoryException("Cannot start Git.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(TimeSpan.FromMinutes(write ? 10 : 2));
        void Kill()
        {
            try { proc.Kill(true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        using var registration = stop.Token.Register(Kill);
        var stdout = ReadAsync(proc.StandardOutput.BaseStream, outputLimit);
        var stderr = ReadAsync(proc.StandardError.BaseStream, 128 * 1024);
        try
        {
            if (input != null)
                await proc.StandardInput.BaseStream.WriteAsync(Encoding.GetBytes(input), stop.Token);
            proc.StandardInput.Close();
            await Task.WhenAll(stdout, stderr, proc.WaitForExitAsync(stop.Token));
            stop.Token.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0 && !(diffExit && proc.ExitCode == 1))
            {
                var reason = Redact(System.Text.Encoding.UTF8.GetString((await stderr).AsSpan()));
                throw new RepositoryException(reason.Length == 0 ? $"Git failed ({proc.ExitCode})" : reason);
            }
            return await stdout;
        }
        catch
        {
            Kill();
            throw;
        }

        async Task<ArraySegment<byte>> ReadAsync(Stream stream, int limit)
        {
            var buffer = new byte[16384];
            using var output = new MemoryStream();
            while (await stream.ReadAsync(buffer, stop.Token) is var length && length > 0)
            {
                // Even when a hook is noisy or uses a legacy encoding, drain both pipes and
                // determine the outcome from Git's exit code. Never kill an in-flight write for a preview limit.
                if (write)
                {
                    output.Write(buffer, 0, Math.Min(length, limit - (int)output.Length));
                    continue;
                }
                if (output.Length + length > limit)
                {
                    Kill();
                    throw new RepositoryException("Git output exceeds the preview limit.", -32030);
                }
                output.Write(buffer, 0, length);
            }
            return new(output.GetBuffer(), 0, (int)output.Length);
        }
    }

    public static string Redact(string text)
    {
        var safe = Credentials().Replace(text.Trim(), "$1[hidden]@");
        safe = UrlSuffix().Replace(safe, "$1?[hidden]");
        return safe[..Math.Min(2048, safe.Length)];
    }

    [GeneratedRegex(@"\b([a-zA-Z][a-zA-Z0-9+.\-]*://[^\s?#]*)[?#][^\s]*")]
    private static partial Regex UrlSuffix();

    [GeneratedRegex(@"\b([a-zA-Z][a-zA-Z0-9+.\-]*://)[^\s/]*@")]
    private static partial Regex Credentials();
}
