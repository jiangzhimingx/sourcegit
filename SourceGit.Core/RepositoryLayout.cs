using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    // Only immutable comparisons may be scoped to a child. A child must
    // acquire its own repo ID and permissions before accepting any write.
    private async Task<Reply> ReadModuleRevisionAsync(string method, Query q, CancellationToken ct)
    {
        if (method is not ("submodule.revision" or "history.compare" or "diff.open" or "media.read"))
            throw Invalid();
        var module = ValidatePath(q.Module);
        var root = Path.Combine(_git.Root, module);
        var entries = await Run(["ls-files", "--stage", "-z", "--", module], ct);
        if (!entries.StartsWith("160000 ", StringComparison.Ordinal) ||
            !entries.Contains("\t" + module + "\0", StringComparison.Ordinal) ||
            !Path.Exists(Path.Combine(root, ".git")))
        {
            if (method == "submodule.revision")
                return new() { Commits = [] };
            throw Invalid();
        }

        Oid(q.Right);
        await using var child = new RepositorySession { _git = new Git(root) };
        if (method == "submodule.revision")
        {
            try
            {
                var revision = await child.HistoryAsync(new Query { Module = module, Right = q.Right }, ct);
                var message = await child.Run(["show", "--no-patch", "--no-show-signature", "--format=%B", q.Right], ct);
                return revision with
                {
                    Text = message.TrimEnd(),
                    UncommittedChanges = q.Action == "dirty" ? GitChanges.Status(await child.StatusAsync(ct)).Count : 0,
                };
            }
            catch (RepositoryException e) when (e.Code == -32020)
            {
                // The referenced commit may be absent in a shallow submodule.
                return new() { Commits = [] };
            }
        }
        if (method == "media.read")
            return await child.ReadMediaAsync(method, q, ct);
        Oid(q.Left);
        return method == "history.compare" ? await child.CompareAsync(q, ct) : await child.DiffAsync(q, ct);
    }

    private bool? _worktreeZero;

    private async Task<List<WorktreeInfo>> ReadWorktreesAsync(CancellationToken ct)
    {
        string data = null;
        if (_worktreeZero != false)
        {
            try
            {
                data = await Run(["worktree", "list", "--porcelain", "-z"], ct);
                _worktreeZero = true;
            }
            catch (RepositoryException e) when (e.Message.Contains("unknown switch", StringComparison.Ordinal) ||
                                                 e.Message.Contains("unknown option", StringComparison.Ordinal))
            {
                // Ubuntu 20.04 ships Git 2.25, before -z and the "locked" field.
                _worktreeZero = false;
            }
        }
        data ??= await Run(["worktree", "list", "--porcelain"], ct);

        var result = new List<WorktreeInfo>();
        foreach (var block in data.Split(_worktreeZero == true ? "\0\0" : "\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = block.Split(_worktreeZero == true ? '\0' : '\n', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 0 || !fields[0].StartsWith("worktree ", StringComparison.Ordinal))
                continue;
            var path = fields[0][9..];
            if (!Path.IsPathFullyQualified(path))
                continue;
            var head = fields.FirstOrDefault(x => x.StartsWith("HEAD ", StringComparison.Ordinal))?[5..] ?? "";
            var branch = fields.FirstOrDefault(x => x.StartsWith("branch ", StringComparison.Ordinal))?[7..] ?? "";
            var locked = fields.Any(x => x == "locked" || x.StartsWith("locked ", StringComparison.Ordinal));
            if (_worktreeZero == false && result.Count > 0 && !locked)
            {
                var gitFile = Path.Combine(path, ".git");
                if (File.Exists(gitFile))
                {
                    try
                    {
                        var line = File.ReadLines(gitFile).FirstOrDefault();
                        if (line?.StartsWith("gitdir: ", StringComparison.Ordinal) == true)
                        {
                            var admin = Path.GetFullPath(line[8..], path);
                            locked = Path.GetDirectoryName(admin) == Path.Combine(_common, "worktrees") &&
                                File.Exists(Path.Combine(admin, "locked"));
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // Other worktrees may be on an unmounted volume.
                    }
                }
            }
            result.Add(new(path, Path.GetRelativePath(_git.Root, path), head, branch,
                fields.Contains("bare"), fields.Contains("detached"), locked));
        }
        return result;
    }

    private sealed class ModuleConfig(string name)
    {
        public readonly string Name = name;
        public string Path;
        public string Url = "";
        public string Branch = "HEAD";
    }

    private async Task<List<ModuleInfo>> ReadModulesAsync(List<Change> changes, CancellationToken ct)
    {
        var file = Path.Combine(_git.Root, ".gitmodules");
        if (!File.Exists(file) || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            return [];

        // Use machine-readable records. The submodule name can differ from
        // its location and both names and paths can contain spaces and dots.
        var config = new Dictionary<string, ModuleConfig>();
        string data;
        try
        {
            data = await Run(["config", "-z", "--file", ".gitmodules", "--list"], ct);
        }
        catch (RepositoryException e) when (e.Message.Contains("bad config", StringComparison.Ordinal))
        {
            // A conflict in .gitmodules must not prevent opening the parent.
            return [];
        }
        foreach (var item in data.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = item.Split('\n', 2);
            var key = pair[0];
            var end = key.LastIndexOf('.');
            if (pair.Length != 2 || !key.StartsWith("submodule.", StringComparison.Ordinal) || end <= 10)
                continue;
            var name = key[10..end];
            if (!config.TryGetValue(name, out var module))
                config[name] = module = new(name);
            switch (key[(end + 1)..])
            {
                case "path": module.Path = pair[1]; break;
                case "branch": module.Branch = pair[1]; break;
                case "url": module.Url = Git.Redact(pair[1].Split('?', '#')[0]); break;
            }
        }

        var byPath = new Dictionary<string, ModuleConfig>();
        foreach (var module in config.Values)
        {
            if (!string.IsNullOrEmpty(module.Path) && !module.Path.Split('/').Any(x => x is "" or "." or ".." or ".git"))
                byPath[module.Path] = module;
        }
        var result = new List<ModuleInfo>();
        var changed = changes.Select(x => x.Path).ToHashSet();
        var seen = new HashSet<string>();
        foreach (var paths in byPath.Keys.Chunk(128))
        {
            var index = await Run(["ls-files", "--stage", "-z", "--", ..paths], ct);
            foreach (var entry in index.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!entry.StartsWith("160000 ", StringComparison.Ordinal))
                    continue;
                var tab = entry.IndexOf('\t');
                var path = entry[(tab + 1)..];
                if (!byPath.TryGetValue(path, out var module) || !seen.Add(path))
                    continue;
                var oid = entry[7..(tab - 2)];
                var status = "normal";
                var root = Path.Combine(_git.Root, path);
                if (entry[tab - 1] != '0')
                    status = "unmerged";
                else if (!Path.Exists(Path.Combine(root, ".git")))
                    status = "uninitialized";
                else if (changed.Contains(path))
                {
                    try
                    {
                        var head = (await new Git(root).RunAsync(["rev-parse", "--verify", "HEAD"], ct)).Trim();
                        status = head == oid ? "modified" : "changed";
                        oid = head;
                    }
                    catch (RepositoryException)
                    {
                        status = "uninitialized";
                    }
                }
                result.Add(new(module.Name, path, oid, module.Url, module.Branch, status));
            }
        }
        result.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return result;
    }
}
