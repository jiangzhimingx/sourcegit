using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using SourceGit.Contracts;
using SourceGit.Protocol;

namespace SourceGit.RemoteClient;

// A deliberately allowlisted, in-memory log. Never format a Query, command,
// profile, stderr, exception message or repository content into this report.
public sealed class SshDiagnostics
{
    private readonly Queue<string> _events = new();
    private string _platform;
    private readonly string _header = $"SourceGit {BuildVersion()} · " +
        $"{RuntimeInformation.RuntimeIdentifier} · .NET {Environment.Version} · SSH protocol {Wire.Version}\n" +
        $"frameLimit={Wire.MaxFrame} replyLimit={Wire.MaxReply}";

    private static string BuildVersion()
    {
        var app = Assembly.GetEntryAssembly();
        var version = app?.GetName().Version?.ToString() ?? "unknown";
        var suffix = app?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+');
        return suffix is [_, { Length: >= 12 } hash] && hash.All(Uri.IsHexDigit) ? $"{version}+{hash[..12]}" : version;
    }

    public string Snapshot()
    {
        lock (_events)
            return _header + _platform + "\n" + string.Join('\n', _events);
    }

    internal void Record(string entry)
    {
        lock (_events)
        {
            if (_events.Count >= 200)
                _events.Dequeue();
            _events.Enqueue($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} {entry}");
        }
    }

    internal void Detected(SshServerInfo server)
    {
        var digest = server.Digest == null ? "manual" : server.Digest[..12];
        lock (_events)
            _platform = $"\nplatform={server.Runtime} glibc={server.Glibc} git={server.Git} serverBuild={digest}";
        Record($"server.detected installed={server.Installed}");
    }

    internal static string Operation(string method) => method switch
    {
        "session.hello" or "server.list" or "server.complete" or "server.plan" or "server.create" or "repo.open" or "repo.refresh" or "repo.close" or
        "submodule.revision" or "history.file" or "history.page" or "history.detail" or "history.tree" or "history.files" or "history.blob" or
        "history.compare" or "history.blame" or "diff.open" or "working.plan" or "working.apply" or
        "conflict.open" or "index.assumed" or "index.amend" or "index.patch" or "lfs.locks" or "lfs.object" or "lfs.status" or
        "media.activity" or "media.blame" or "media.contains" or "media.patch" or "media.read" or "media.signature" or
        "ref.description" or "ref.merge-message" or "ref.merge-mode" or "ref.stash-patch" or "ref.tag-sign" or
        "ref.test-merge" or "ref.test-rebase" or "sync.remotes" or "tool.archive" or "tool.authors" or
        "tool.patch" or "tool.rebase" or "tool.settings" or "tool.template" or "operation.status" => method,
        _ => "unknown",
    };

    internal static string Counts(Reply result)
    {
        if (result.References != null)
            return $" refs={result.References.Count} changes={result.Changes?.Count} stashes={result.StashEntries?.Count} modules={result.Submodules?.Count} worktrees={result.Worktrees?.Count}";
        if (result.Folders != null)
            return $" folders={result.Folders.Count} more={result.More}";
        if (result.Commits != null)
            return $" commits={result.Commits.Count} more={result.More}";
        if (result.Changes != null)
            return $" changes={result.Changes.Count}";
        return string.Empty;
    }

    public void Failure(Exception error)
    {
        var kind = error switch
        {
            RepositoryException rpc => $"rpc={rpc.Code}",
            TimeoutException => "timeout",
            OperationCanceledException => "canceled",
            ServerRequiredException => "server-required",
            InvalidDataException => "invalid-data",
            EndOfStreamException => "unexpected-eof",
            IOException => "io",
            _ => "application",
        };
        Record($"error {kind} {Category(error.Message)}");
    }

    internal static string Category(string message)
    {
        bool Has(string value) => message.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("host key")) return "host-key";
        if (Has("permission denied")) return "permission-denied";
        if (Has("resolve hostname")) return "dns";
        if (Has("connection refused")) return "connection-refused";
        if (Has("timeout") || Has("timed out")) return "timeout";
        if (Has("SHA-256") || Has("checksum")) return "server-checksum";
        if (Has("glibc")) return "glibc";
        if (Has("keychain")) return "keychain";
        if (Has("Git output exceeds")) return "git-output-limit";
        if (Has("too large") || Has("MiB limit")) return "rpc-size-limit";
        if (Has("UTF-8")) return "encoding";
        if (Has("Incompatible") || Has("RPC") || Has("response chunk")) return "protocol";
        if (Has("not a git repository") || Has("repository root")) return "repository-path";
        if (Has("dubious ownership")) return "git-ownership";
        if (Has("requires Git")) return "git-version";
        if (Has("Unsupported system")) return "platform";
        if (Has("SSH output")) return "shell-startup";
        if (Has("directory")) return "directory";
        if (Has("server")) return "server";
        return "other";
    }

    internal async Task<T> TraceAsync<T>(string step, Func<Task<T>> run)
    {
        var started = Stopwatch.GetTimestamp();
        Record($"{step} start");
        try
        {
            var result = await run().ConfigureAwait(false);
            Record($"{step} ok {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms");
            return result;
        }
        catch (Exception e)
        {
            Record($"{step} failed {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}ms");
            Failure(e);
            throw;
        }
    }
}
