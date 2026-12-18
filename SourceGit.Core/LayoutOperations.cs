using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    // The UI selects a typed action. All path resolution, Git argument building
    // and revalidation before a write happen on the machine owning the checkout.
    private async Task<(string, Command, string)> PrepareLayoutAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        Command command;
        if (q.Action.StartsWith("worktree-", StringComparison.Ordinal))
        {
            proof += Hash(string.Join('\0', info.Worktrees.Select(w => $"{w.Path}\0{w.Head}\0{w.Branch}\0{w.Locked}")));
            command = await WorktreeCommandAsync(q, info, ct);
        }
        else
        {
            var config = Path.Combine(_git.Root, ".gitmodules");
            if (File.Exists(config))
            {
                if (File.GetAttributes(config).HasFlag(FileAttributes.ReparsePoint))
                    throw Invalid();
                proof += Hash(await Run(["config", "-z", "--file", ".gitmodules", "--list"], ct));
            }
            proof += Hash(string.Join('\0', info.Submodules.Select(m => $"{m.Path}\0{m.Oid}\0{m.Status}")));
            command = SubmoduleCommand(q, info);
        }

        // Include the destination checkout in the preview and stale-state check.
        string review = "";
        var affected = q.Action switch
        {
            "worktree-remove" => q.Destination,
            "submodule-remove" or "submodule-deinit" => Path.Combine(_git.Root, q.Path),
            _ => null
        };
        if (affected != null && Path.Exists(Path.Combine(affected, ".git")))
        {
            var other = new Git(affected);
            var changes = await other.RunAsync(["status", "--porcelain", "-z", "-uall", "--ignore-submodules=none"], ct);
            proof += Hash(changes);
            if (changes.Length > 0)
            {
                if (!q.Force)
                    throw new RepositoryException("The checkout has local changes. Review them before removing it.");
                proof += Hash(await other.RunAsync(["diff", "HEAD", "--binary", "--no-ext-diff", "--no-textconv"], ct));
                review = "\nLocal changes in this checkout will be lost.";
            }
        }

        string Preview(string[] args) => "git " + string.Join(' ', args.Select(x =>
            x == q.Url ? Git.Redact(x.Split('?', '#')[0]) : x));
        var description = $"[{info.Branch}] {Preview(command.Args)}{review}";
        if (command.FollowUp != null)
            description += "\n" + Preview(command.FollowUp);
        return (proof, command, description);
    }

    private async Task<Command> WorktreeCommandAsync(Query q, Reply info, CancellationToken ct)
    {
        if (q.Action == "worktree-prune")
            return new(["worktree", "prune", "-v"]);

        var destination = q.Destination;
        if (string.IsNullOrWhiteSpace(destination) || destination.Any(char.IsControl))
            throw Invalid();
        if (q.Action == "worktree-add")
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination, _git.Root));
            if (path.Split('/').Contains(".git") || info.Worktrees.Any(w => w.Path == path) ||
                File.Exists(path) || (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any()))
                throw new RepositoryException("Choose a new or empty worktree directory.", -32602);

            var source = q.SourceRef;
            if (source != null && !info.References.Any(x => x.Name == source))
                throw Invalid();
            if (source?.StartsWith("refs/heads/", StringComparison.Ordinal) == true)
            {
                if (info.Worktrees.Any(x => x.Branch == source))
                    throw Invalid();
                return new(["worktree", "add", "--", path, source[11..]]);
            }
            if (source != null && !source.StartsWith("refs/remotes/", StringComparison.Ordinal))
                throw Invalid();

            var branch = string.IsNullOrEmpty(q.Target) ? Path.GetFileName(path) : q.Target;
            if (branch.StartsWith('-') || info.References.Any(x => x.Name == "refs/heads/" + branch))
                throw Invalid();
            await Run(["check-ref-format", "refs/heads/" + branch], ct);
            if (source == null)
                return new(["worktree", "add", "-b", branch, "--", path]);
            return new(["worktree", "add", q.Track ? "--track" : "--no-track", "-b", branch, "--", path, source]);
        }

        var linked = info.Worktrees.Skip(1).FirstOrDefault(x => x.Path == destination);
        if (linked == null || linked.Bare)
            throw Invalid();
        return q.Action switch
        {
            "worktree-lock" when !linked.Locked => new(["worktree", "lock", "--", destination]),
            "worktree-unlock" when linked.Locked => new(["worktree", "unlock", "--", destination]),
            "worktree-remove" when !linked.Locked && linked.RelativePath != "." =>
                new(q.Force ? ["worktree", "remove", "--force", "--", destination] : ["worktree", "remove", "--", destination]),
            _ => throw Invalid()
        };
    }

    private Command SubmoduleCommand(Query q, Reply info)
    {
        if (q.Action is "submodule-add" or "submodule-update" && !_network)
            throw new RepositoryException("Allow network operations to add or update submodules.", -32601);

        string ModulePath(string path)
        {
            ValidatePath(path);
            if (path.Any(char.IsControl) || !info.Submodules.Any(x => x.Path == path))
                throw Invalid();
            return path;
        }

        // Git 2.25 writes set-branch and set-url under the path rather than
        // the configured name. Address the actual subsection and sync the URL.
        string ModuleKey(string path, string setting)
        {
            var name = info.Submodules.First(x => x.Path == path).Name;
            if (name.Any(char.IsControl))
                throw Invalid();
            return $"submodule.{name}.{setting}";
        }

        string NewPath(string path)
        {
            ValidatePath(path);
            if (path.StartsWith('-') || path.Any(char.IsControl))
                throw Invalid();
            var dest = _git.Root;
            foreach (var part in path.Split('/'))
            {
                dest = Path.Combine(dest, part);
                if (new DirectoryInfo(dest).LinkTarget != null)
                    throw Invalid();
            }
            if (Path.Exists(dest))
                throw new RepositoryException("The submodule destination already exists.", -32602);
            return path;
        }

        if (q.Action is "submodule-add" or "submodule-url")
        {
            if (string.IsNullOrWhiteSpace(q.Url) || q.Url.Length > 4096 || q.Url.StartsWith('-') ||
                q.Url.Any(char.IsControl) || q.Url.Contains("::", StringComparison.Ordinal) && !q.Url.Contains("://", StringComparison.Ordinal) ||
                q.Url.Contains("://", StringComparison.Ordinal) && !q.Url.StartsWith("https://", StringComparison.Ordinal) &&
                !q.Url.StartsWith("http://", StringComparison.Ordinal) && !q.Url.StartsWith("ssh://", StringComparison.Ordinal) &&
                !q.Url.StartsWith("git://", StringComparison.Ordinal) && !q.Url.StartsWith("file://", StringComparison.Ordinal))
                throw Invalid();
            if (q.Action == "submodule-url")
                return new(["config", "--file", ".gitmodules", ModuleKey(ModulePath(q.Path), "url"), q.Url],
                    FollowUp: ["submodule", "sync", "--", q.Path]);

            var path = NewPath(q.Path);
            // Trust only the explicit local source for this one add, never a
            // file URL discovered inside a recursively checked out project.
            string[] args = Path.IsPathFullyQualified(q.Url) || q.Url.StartsWith("file://", StringComparison.Ordinal)
                ? ["-c", "protocol.file.allow=always", "submodule", "add", "--", q.Url, path]
                : ["submodule", "add", "--", q.Url, path];
            return new(args, FollowUp: q.Recursive ? ["submodule", "update", "--init", "--recursive", "--", path] : null);
        }

        if (q.Action == "submodule-update")
        {
            if (q.Paths is not { Length: > 0 and <= 512 })
                throw Invalid();
            var args = new List<string> { "submodule", "update" };
            if (q.Initialize) args.Add("--init");
            if (q.Recursive) args.Add("--recursive");
            if (q.UseRemote) args.Add("--remote");
            args.Add("--");
            args.AddRange(q.Paths.Select(ModulePath));
            return new([..args]);
        }

        var module = ModulePath(q.Path);
        return q.Action switch
        {
            "submodule-branch" => new(string.IsNullOrEmpty(q.Target) || q.Target == "HEAD"
                ? ["config", "--file", ".gitmodules", "--unset-all", ModuleKey(module, "branch")]
                : ["config", "--file", ".gitmodules", ModuleKey(module, "branch"), q.Target]),
            "submodule-move" => new(["mv", "--", module, NewPath(q.Destination)]),
            "submodule-deinit" => new(q.Force ? ["submodule", "deinit", "-f", "--", module] : ["submodule", "deinit", "--", module]),
            "submodule-remove" => new(q.Force ? ["rm", "-f", "--", module] : ["rm", "--", module]),
            _ => throw Invalid()
        };
    }
}
