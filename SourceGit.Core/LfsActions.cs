using System.Security.Cryptography;
using System.Text.Json;
using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    private async Task<Reply> ReadLfsAsync(string method, Query q, CancellationToken ct)
    {
        if (method == "lfs.object")
            return await ReadLfsObjectAsync(q.Right, q.Action == "export" ? MediaLimits.Export : MediaLimits.Preview, ct);

        if (method == "lfs.locks")
        {
            var remotes = (await Run(["remote"], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            RequireLfsRemote(q.Target, remotes);
            await RequireLfsAsync(ct);
            return new() { LfsLocks = await LfsLocksAsync(q.Target, ct) };
        }

        if (method != "lfs.status")
            throw new RepositoryException("Unsupported Git LFS operation.", -32601);

        var version = await LfsVersionAsync(ct);
        if (version == null)
            return new() { Lfs = new(null, false, false, []) };

        // Even 'git lfs track' with no arguments can install hooks. Inspect the
        // checkout directly so opening a menu never modifies the repository.
        var hooks = await LfsHooksAsync(ct);
        var installed = await HasLfsHookAsync(hooks, ct);
        var filtered = q.Path != null &&
            (await Run(["check-attr", "-z", "filter", "--", q.Path], ct)) == q.Path + "\0filter\0lfs\0";
        var attrs = await LfsFileAsync(_git.Root, ".gitattributes", ct);
        return new() { Lfs = new(version, installed, filtered, LfsPatterns(attrs)) };
    }

    private async Task<string> LfsVersionAsync(CancellationToken ct)
    {
        try
        {
            var version = (await Run(["lfs", "version"], ct)).Split(' ', '\n')[0];
            if (version.StartsWith("git-lfs/", StringComparison.Ordinal) && version.Length < 100)
                return version;
        }
        catch (RepositoryException ex) when (ex.Code == -32020) { }
        return null;
    }

    private async Task<string> RequireLfsAsync(CancellationToken ct) =>
        await LfsVersionAsync(ct) ?? throw new RepositoryException("Git LFS is unavailable on this server.", -32601);

    private void RequireLfsRemote(string target, string[] remotes)
    {
        if (!_network)
            throw new RepositoryException("Allow network operations to access the Git LFS server.", -32601);
        if (string.IsNullOrWhiteSpace(target) || target.Length > 256 || target.StartsWith('-') ||
            target.Any(char.IsControl) || target.Contains('/') || target.Contains(':') || !remotes.Contains(target))
            throw Invalid();
    }

    // Never follow a symlink into a different checkout, hook directory or object cache.
    private static string LfsPath(string root, string relative)
    {
        var path = root;
        foreach (var part in relative.Split('/'))
        {
            if (part is "" or "." or "..")
                throw Invalid();
            path = Path.Combine(path, part);
            if (new FileInfo(path).LinkTarget != null)
                throw Invalid();
        }
        return path;
    }

    private static async Task<string> LfsFileAsync(string root, string relative, CancellationToken ct)
    {
        var path = LfsPath(root, relative);
        if (!File.Exists(path))
            return null;
        var data = await WorktreeFile.ReadAsync(root, relative, 1024 * 1024, ct);
        return Git.Encoding.GetString(data);
    }

    private async Task<string> LfsHooksAsync(CancellationToken ct)
    {
        var hooks = Path.GetFullPath((await Run(["rev-parse", "--git-path", "hooks"], ct)).TrimEnd('\n'), _git.Root);
        // --local limits filter settings, but core.hooksPath may still point to a shared directory.
        foreach (var root in new[] { _common, _git.Root })
        {
            if (hooks.StartsWith(root + "/", StringComparison.Ordinal))
                return LfsPath(root, Path.GetRelativePath(root, hooks));
        }
        throw new RepositoryException("The configured hooks directory is outside this repository.");
    }

    private static async Task<bool> HasLfsHookAsync(string hooks, CancellationToken ct)
        => (await LfsFileAsync(hooks, "pre-push", ct))?.Contains("git lfs pre-push", StringComparison.Ordinal) == true;

    private static string LfsPattern(string line)
    {
        var fields = line.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 1 && !fields[0].StartsWith('#') && fields.Contains("filter=lfs")
            ? fields[0].Replace("[[:space:]]", " ", StringComparison.Ordinal) : null;
    }

    private static string[] LfsPatterns(string attrs) => attrs == null ? [] :
        attrs.Split('\n').Select(LfsPattern).Where(x => x != null).Distinct().ToArray();

    // git-lfs 3.6 silently ignores patterns escaped by track --filename.
    // Remove only the matching attribute lines through Git.
    private async Task<Command> UntrackEscapedAsync(string attrs, string pattern, CancellationToken ct)
    {
        var patch = new System.Text.StringBuilder("--- a/.gitattributes\n+++ b/.gitattributes\n");
        var lines = attrs.Split('\n');
        int removed = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            if (LfsPattern(lines[i]) != pattern)
                continue;
            patch.Append($"@@ -{i + 1},1 +{i - removed},0 @@\n-{lines[i]}\n");
            if (i == lines.Length - 1)
                patch.Append("\\ No newline at end of file\n");
            removed++;
        }
        var input = patch.ToString();
        await _git.RunAsync(["apply", "--unidiff-zero", "--check"], ct, input);
        return new(["apply", "--unidiff-zero"], input);
    }

    // Only transfer an existing, bounded, content-addressed object. A missing
    // object leaves the pointer visible until an explicit fetch or pull.
    private async Task<Reply> ReadLfsObjectAsync(string oid, int limit, CancellationToken ct)
    {
        if (oid?.Length != 64 || !oid.All(char.IsAsciiHexDigitLower))
            throw Invalid();
        _git.Identity.Verify();
        var relative = $"lfs/objects/{oid[..2]}/{oid[2..4]}/{oid}";
        if (!File.Exists(LfsPath(_common, relative)))
            return new() { State = "missing" };
        await using var file = WorktreeFile.Open(_common, relative);
        if (file.Length > limit)
            return new() { State = "large", Size = file.Length };
        var data = await WorktreeFile.ReadAsync(file, limit, ct);
        if (Convert.ToHexStringLower(SHA256.HashData(data)) != oid)
            throw new RepositoryException("Git LFS object checksum mismatch.");
        return new() { State = "cached", Data = data, Size = data.Length };
    }

    private async Task<List<LfsLock>> LfsLocksAsync(string remote, CancellationToken ct)
    {
        // Report authenticated ownership from the LFS server. Matching a display
        // name against user.name can falsely identify another user's locks.
        var json = await Run(["lfs", "locks", "--json", "--verify", $"--remote={remote}"], ct);
        var locks = new List<LfsLock>();
        try
        {
            using var result = JsonDocument.Parse(json);
            foreach (var group in new[] { "ours", "theirs" })
            {
                if (!result.RootElement.TryGetProperty(group, out var entries) || entries.ValueKind == JsonValueKind.Null)
                    continue;
                foreach (var item in entries.EnumerateArray())
                {
                    var id = item.GetProperty("id").GetString();
                    var path = ValidatePath(item.GetProperty("path").GetString());
                    var owner = item.TryGetProperty("owner", out var user) && user.ValueKind == JsonValueKind.Object &&
                        user.TryGetProperty("name", out var name) ? name.GetString() : null;
                    if (string.IsNullOrEmpty(id) || id.Length > 256 ||
                        !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                        throw Invalid();
                    locks.Add(new(id, path, owner ?? "", group == "ours"));
                }
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new RepositoryException("Invalid response from the Git LFS lock server.");
        }
        return locks;
    }

    private async Task<(string, Command, string)> PrepareLfsAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        if (q.Expected != null && q.Expected != info.Fingerprint)
            throw Stale();
        var remote = q.Target;
        var verifyPrune = q.Action == "lfs-prune" &&
            (await Run(["config", "--type=bool", "--default=false", "--get", "lfs.pruneverifyremotealways"], ct)).Trim() == "true";
        if (verifyPrune)
            remote = (await Run(["config", "--default=origin", "--get", "lfs.pruneremotetocheck"], ct)).TrimEnd('\n');
        var network = verifyPrune || q.Action is "lfs-push" or "lfs-pull" or "lfs-fetch" or "lfs-lock" or "lfs-unlock";
        if (network)
            RequireLfsRemote(remote, info.Remotes);

        var version = await RequireLfsAsync(ct);
        LfsPath(_common, "lfs/objects");
        var hooks = await LfsHooksAsync(ct);
        var config = await Run(["config", "--list", "-z"], ct);
        var attrs = await LfsFileAsync(_git.Root, ".gitattributes", ct);
        var lfsConfig = await LfsFileAsync(_git.Root, ".lfsconfig", ct);
        proof += Hash(version + "\0" + hooks + "\0" + config) + Hash(attrs ?? "") + Hash(lfsConfig ?? "");
        foreach (var hook in new[] { "pre-push", "post-merge", "post-checkout", "post-commit" })
            proof += Hash(await LfsFileAsync(hooks, hook, ct) ?? "");

        if (q.Action == "lfs-install")
        {
            LfsPath(_common, "config");
            return (proof, new(["lfs", "install", "--local"]), $"[{info.Branch}] git lfs install --local\n{hooks}");
        }
        if (!await HasLfsHookAsync(hooks, ct))
            throw new RepositoryException("Install Git LFS hooks in this repository first.");

        var details = "";
        if (network)
        {
            var push = q.Action == "lfs-push";
            var urls = await Run(push ? ["remote", "get-url", "--push", "--all", remote] :
                ["remote", "get-url", "--all", remote], ct);
            proof += Hash(urls);
            var options = lfsConfig == null ? config :
                config + await Run(["config", "--file", ".lfsconfig", "-z", "--list"], ct);
            foreach (var entry in options.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = entry.Split('\n', 2);
                if (fields.Length == 2 && (fields[0] == "lfs.url" || fields[0] == $"remote.{remote}.lfsurl" ||
                    push && (fields[0] == "lfs.pushurl" || fields[0] == $"remote.{remote}.lfspushurl")))
                    urls += fields[1] + "\n";
            }
            foreach (var url in urls.Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct())
                details += "\n" + Git.Redact(url.Split('?', '#')[0]);
        }

        string[] args;
        switch (q.Action)
        {
            case "lfs-track":
            case "lfs-untrack":
                var pattern = ValidatePath(q.LfsPattern);
                if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 4096 || pattern.Any(char.IsControl) ||
                    pattern.StartsWith('#') || pattern.StartsWith('!'))
                    throw Invalid();
                if (q.Action == "lfs-untrack")
                {
                    if (!LfsPatterns(attrs).Contains(pattern))
                        throw Stale();
                    if (pattern.Contains('\\'))
                        return (proof, await UntrackEscapedAsync(attrs, pattern, ct),
                            $"[{info.Branch}] git apply · .gitattributes\nRemove Git LFS pattern {pattern}");
                    args = ["lfs", "untrack", "--", pattern];
                }
                else
                {
                    if (q.LfsFilename)
                        LfsPath(_git.Root, pattern);
                    args = q.LfsFilename ? ["lfs", "track", "--filename", "--", pattern] : ["lfs", "track", "--", pattern];
                }
                break;
            case "lfs-prune":
                if (config.Split('\0').Any(x => x.StartsWith("lfs.storage\n", StringComparison.Ordinal)))
                    throw new RepositoryException("Cannot prune a custom Git LFS storage directory that may be shared.");
                var preview = await Run(["lfs", "prune", "--dry-run", "--verbose", "--no-verify-remote"], ct);
                proof += Hash(preview);
                details += "\n" + Git.Redact(preview);
                args = verifyPrune ? ["lfs", "prune", "--verify-remote"] : ["lfs", "prune", "--no-verify-remote"];
                break;
            case "lfs-fetch":
            case "lfs-pull":
            case "lfs-push":
                if (q.Action == "lfs-pull")
                    proof += Hash(await Run(["diff", "--full-index", "--no-ext-diff", "--no-textconv"], ct));
                // Git LFS 3 requires an explicit ref for push. Restrict it to the reviewed HEAD.
                args = q.Action == "lfs-push" ? ["lfs", "push", remote, Oid(info.Head)] : ["lfs", q.Action[4..], remote];
                break;
            case "lfs-lock":
                var path = ValidatePath(q.Path);
                if (path.Any(char.IsControl) || !File.Exists(LfsPath(_git.Root, path)))
                    throw Invalid();
                CheckScope(path, info.Changes);
                args = ["lfs", "lock", $"--remote={remote}", "--", path];
                break;
            case "lfs-unlock":
                if (q.LfsLockIds is { Length: 0 or > 512 } || (q.Path == null) == (q.LfsLockIds == null))
                    throw Invalid();
                var locks = await LfsLocksAsync(remote, ct);
                var ids = q.LfsLockIds?.ToHashSet(StringComparer.Ordinal);
                var selected = locks.Where(x => ids?.Contains(x.Id) ?? x.Path == q.Path)
                    .OrderBy(x => x.Id, StringComparer.Ordinal).ToList();
                if (selected.Count is 0 or > 512 || selected.Count != (q.LfsLockIds?.Length ?? 1))
                    throw Stale();
                if (selected.Count > 1 && q.Force || !q.Force && selected.Any(x => !x.IsMine))
                    throw new RepositoryException("Use force unlock on an individual lock owned by another user.");
                static string Label(string text) => text.Replace('\r', '␍').Replace('\n', '↵').Replace('\t', '⇥');
                foreach (var item in selected)
                {
                    // Git LFS 2 checks each worktree file during unlock. Validate
                    // the entire batch before any previously selected lock is lost.
                    var file = LfsPath(_git.Root, item.Path);
                    if (version.StartsWith("git-lfs/2.", StringComparison.Ordinal))
                    {
                        if (!File.Exists(file))
                            throw new RepositoryException("Git LFS 2 needs the locked file in this worktree. Restore it or upgrade Git LFS before unlocking.");
                        if (!q.Force && info.Changes.Exists(c => c.Path == item.Path))
                            throw new RepositoryException("Git LFS 2 cannot unlock files with uncommitted changes.");
                    }
                    proof += Hash($"{item.Id}\0{item.Path}\0{item.Owner}\0{item.IsMine}");
                    details += $"\n{Label(item.Path)} · {Label(item.Owner)} · {item.Id}";
                }
                args = q.Force ? ["lfs", "unlock", $"--remote={remote}", "--force"] : ["lfs", "unlock", $"--remote={remote}"];
                async Task UnlockAsync(CancellationToken token)
                {
                    foreach (var item in selected)
                        await _git.RunAsync([..args, $"--id={item.Id}"], token, write: true);
                }
                return (proof, new(null, Execute: UnlockAsync), $"[{info.Branch}] git {string.Join(' ', args)}{details}");
            default:
                throw Invalid();
        }
        // LFS pull uses its own :(top,attr:filter=lfs) pathspec internally.
        // No client-supplied paths go to these commands.
        string[] command = q.Action is "lfs-pull" or "lfs-fetch" or "lfs-push"
            ? ["--no-literal-pathspecs", ..args] : args;
        return (proof, new(command), $"[{info.Branch}] git {string.Join(' ', args)}{details}");
    }
}
