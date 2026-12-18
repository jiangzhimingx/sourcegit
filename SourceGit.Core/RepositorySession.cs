using System.Security.Cryptography;
using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession : IRepositorySession
{
    private Git _git;
    private string _id;
    private string _common;
    private string _gitDir;
    private bool _bare;
    private bool _write;
    private bool _network;
    private readonly List<FileSystemWatcher> _watchers = [];
    private long _epoch;
    private Timer _timer;

    public event Action Changed;

    public async Task<Reply> CallAsync(string method, Query query, CancellationToken cancellation = default)
    {
        if (method == "repo.open" && _git == null)
            return await OpenAsync(query, cancellation);
        if (_git == null || query.RepoId != _id)
            throw new RepositoryException("Invalid repository session.", -32001);
        if (query.Path != null)
            ValidatePath(query.Path);
        if (_bare && (query.Module != null || method.StartsWith("index.", StringComparison.Ordinal) ||
            method.StartsWith("conflict.", StringComparison.Ordinal) || method.StartsWith("lfs.", StringComparison.Ordinal) ||
            method is "history.blame" or "tool.template" ||
            (method is "diff.open" or "media.read" or "media.blame" or "media.patch" or "history.compare"
                && (string.IsNullOrEmpty(query.Right) || query.Left is { Length: 0 }))))
            throw new RepositoryException("This operation requires a working tree.");
        if (query.Module != null)
            return await ReadModuleRevisionAsync(method, query, cancellation);
        if (method.StartsWith("index.", StringComparison.Ordinal))
            return await ReadIndexAsync(method, query, cancellation);
        if (method.StartsWith("conflict.", StringComparison.Ordinal))
            return await ReadConflictAsync(method, query, cancellation);
        if (method.StartsWith("ref.", StringComparison.Ordinal))
            return await ReadRefAsync(method, query, cancellation);
        if (method.StartsWith("sync.", StringComparison.Ordinal))
            return await ReadSyncAsync(method, query, cancellation);
        if (method.StartsWith("lfs.", StringComparison.Ordinal))
            return await ReadLfsAsync(method, query, cancellation);
        if (method.StartsWith("media.", StringComparison.Ordinal))
            return await ReadMediaAsync(method, query, cancellation);
        if (method.StartsWith("tool.", StringComparison.Ordinal))
            return await ReadToolAsync(method, query, cancellation);
        return method switch
        {
            "repo.refresh" => await RefreshAsync(cancellation),
            "history.file" => await FileHistoryAsync(query, cancellation),
            "history.page" => await HistoryAsync(query, cancellation),
            "history.compare" => await CompareAsync(query, cancellation),
            "history.detail" => new() { Text = await Run(["show", "--no-show-signature", "--no-patch", "--format=%B", Oid(query.Right)], cancellation) },
            "history.tree" => await TreeAsync(query, cancellation),
            "history.files" => new() { Text = await Run(["ls-tree", "-rz", "--name-only", Oid(query.Right)], cancellation) },
            "history.blob" => new() { Text = await Run(["cat-file", "blob", $"{Oid(query.Right)}:{ValidatePath(query.Path)}"], cancellation) },
            "history.blame" => new() { Text = await Run(["blame", "--", ValidatePath(query.Path)], cancellation) },
            "diff.open" => await DiffAsync(query, cancellation),
            "working.plan" when _write => await PlanAsync(query, cancellation),
            "working.apply" when _write => await ApplyAsync(query, cancellation),
            "operation.status" => CheckOperation(query),
            _ => throw new RepositoryException("Unsupported operation or read-only repository.", -32601)
        };
    }

    private async Task<Reply> OpenAsync(Query q, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(q.Path) || !Path.IsPathFullyQualified(q.Path) || !Directory.Exists(q.Path))
            throw new RepositoryException("Enter an existing absolute repository root.", -32011);
        var requested = Path.TrimEndingDirectorySeparator(Path.GetFullPath(q.Path));
        if (q.TrustDirectory && (requested.Contains('*') || requested.Any(char.IsControl)))
            throw Invalid();
        // Never modify global trust or extend it to other tabs on this connection.
        var candidate = new Git(q.Path) { TrustedDirectory = q.TrustDirectory ? requested : null };
        async Task<bool> IsBareAsync() => (await candidate.RunAsync(["rev-parse", "--is-bare-repository"], ct)).Trim() == "true";
        try
        {
            _bare = await IsBareAsync();
        }
        catch (RepositoryException e) when (q.TrustDirectory && (e.Message.Contains("detected dubious ownership", StringComparison.Ordinal) ||
            e.Message.Contains("unsafe repository", StringComparison.Ordinal)))
        {
            // Older security backports (e.g. Ubuntu 20.04 Git 2.25) ignore
            // command-scope safe.directory. Bind the explicitly approved root
            // instead of asking Git to discover a repository or changing HOME.
            var marker = Path.Combine(requested, ".git");
            candidate = new Git(q.Path)
            {
                TrustedDirectory = requested,
                ExplicitGitDirectory = Path.Exists(marker) ? marker : requested
            };
            _bare = await IsBareAsync();
        }
        string root = (await candidate.RunAsync(["rev-parse", _bare ? "--absolute-git-dir" : "--show-toplevel"], ct)).TrimEnd('\n');
        if (requested != root)
            throw new RepositoryException($"Open the exact repository root: {root}", -32011);

        _git = candidate;
        _id = Guid.NewGuid().ToString("N");
        _write = q.Write;
        _network = q.Write && q.Network;
        // Git 2.25 prints unknown rev-parse options verbatim. Resolve relative paths at the worktree root.
        var common = (await Run(["rev-parse", "--git-common-dir"], ct)).TrimEnd('\n');
        _common = Path.GetFullPath(common, root);
        _gitDir = (await Run(["rev-parse", "--absolute-git-dir"], ct)).TrimEnd('\n');
        _git.Identity = new RepositoryIdentity(root, _gitDir, _common);
        _timer = new Timer(_ =>
        {
            Interlocked.Increment(ref _epoch);
            Changed?.Invoke();
        });
        Watch(root);
        if (_common != root && _common != Path.Combine(root, ".git"))
            Watch(_common);
        if (_gitDir != _common)
            Watch(_gitDir);

        var capabilities = new List<string> { "history", "diff" };
        if (_write)
            capabilities.Add("write");
        if (_network)
            capabilities.Add("network");
        if (_watchers.Count > 0)
            capabilities.Add("watch");
        return await RefreshAsync(ct) with { Root = root, Capabilities = [..capabilities] };
    }

    private void Watch(string path)
    {
        FileSystemWatcher watcher = null;
        try
        {
            watcher = new FileSystemWatcher(path) { IncludeSubdirectories = true };
            watcher.Changed += OnChanged;
            watcher.Created += OnChanged;
            watcher.Deleted += OnChanged;
            watcher.Renamed += OnChanged;
            watcher.Error += (_, _) => Schedule();
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watcher?.Dispose();
            // The client periodically reconciles even when notifications are unavailable.
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (!e.FullPath.EndsWith(".lock", StringComparison.Ordinal))
            Schedule();
    }

    private void Schedule()
    {
        try { _timer.Change(300, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private Task<string> Run(string[] args, CancellationToken ct) => _git.RunAsync(args, ct);

    private async Task<Reply> RefreshAsync(CancellationToken ct)
    {
        var status = await StatusAsync(ct);
        var stashes = _bare ? "" : await Run(["stash", "list", "--format=%gd%x00%H%x00%s%x00%P%x00%ct", "-100"], ct);
        var records = status.Split('\0');
        var branch = records.First(x => x.StartsWith("# branch.head ", StringComparison.Ordinal))[14..];
        var head = records.First(x => x.StartsWith("# branch.oid ", StringComparison.Ordinal))[13..];
        string[] Lines(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var refs = new List<Reference>();
        var listing = await Run(["for-each-ref", "--format=%(refname)%00%(objectname)%00%(*objectname)%00%(upstream)%00%(creatordate:unix)%00%(taggername)%00%(taggeremail)%00%(if)%(tag)%(then)%(subject)%(end)",
            "refs/heads", "refs/remotes", "refs/tags"], ct);
        foreach (var line in Lines(listing))
        {
            var fields = line.Split('\0');
            ulong.TryParse(fields[4], out var time);
            refs.Add(new(fields[0], fields[2].Length > 0 ? fields[2] : fields[1], fields[3], time,
                fields[2].Length > 0, fields[5].Length > 0 ? fields[5] + "±" + fields[6].Trim('<', '>') : null,
                fields[7].Length == 0 ? null : fields[7]));
        }
        var changes = GitChanges.Status(status);
        var entries = Lines(stashes).Select(line => line.Split('\0')).ToList();
        return await WithSyncAsync(new Reply
        {
            RepoId = _id,
            Bare = _bare,
            Epoch = Interlocked.Read(ref _epoch),
            Head = head,
            Branch = branch,
            State = InProgress(),
            Changes = changes,
            Submodules = _bare ? [] : await ReadModulesAsync(changes, ct),
            Worktrees = await ReadWorktreesAsync(ct),
            References = refs,
            Remotes = Lines(await Run(["remote"], ct)),
            StashEntries = entries.ConvertAll(x => new StashEntry(x[0], x[1], x[3], ulong.Parse(x[4]), x[2])),
            Fingerprint = Hash(status + stashes),
            Progress = await ReadProgressAsync(ct),
            Tools = await ToolStateAsync(ct)
        }, ct);
    }

    private async Task<string> StatusAsync(CancellationToken ct)
    {
        if (!_bare)
            return await Run(["status", "--porcelain=v2", "--branch", "-z", "-uall", "--ignore-submodules=none"], ct);

        var head = (await Run(["rev-parse", "--revs-only", "HEAD"], ct)).Trim();
        var branch = (await _git.RunAsync(["symbolic-ref", "-q", "--short", "HEAD"], ct, diffExit: true)).Trim();
        return $"# branch.oid {(head.Length == 0 ? "(initial)" : head)}\0# branch.head {(branch.Length == 0 ? "(detached)" : branch)}\0";
    }

    private string InProgress()
    {
        foreach (var (marker, state) in new[] {
            ("rebase-merge", "rebase"), ("rebase-apply/applying", "am"), ("rebase-apply", "rebase"),
            ("CHERRY_PICK_HEAD", "cherry-pick"), ("MERGE_HEAD", "merge"), ("REVERT_HEAD", "revert"),
            ("BISECT_START", "bisect") })
        {
            if (Path.Exists(Path.Combine(_gitDir, marker)))
                return state;
        }
        return "ready";
    }

    private async Task<Reply> HistoryAsync(Query q, CancellationToken ct)
    {
        if (q.Offset < 0 || q.Offset > 10000000 || q.Search?.Length > 256)
            throw new RepositoryException("Invalid history query.");
        var args = new List<string> { "log", q.DateOrder ? "--date-order" : "--topo-order", "--no-show-signature", "--decorate=full",
            "--format=%H%x00%P%x00%s%x00%an%x00%as%x00%D%x00%ae%x00%at%x00%cn%x00%ce%x00%ct", "-z", "-201", $"--skip={q.Offset}" };
        if (q.Module != null)
            args.Add("-1");
        if (q.FirstParent)
            args.Add("--first-parent");
        if (q.Simplify)
            args.Add("--simplify-by-decoration");
        if (q.Reflog)
            args.Add("--reflog");
        if (q.Action == "sha")
        {
            if (q.Search?.Length is not (>= 6 and <= 64) || !q.Search.All(Uri.IsHexDigit))
                throw new RepositoryException("Expected a commit ID.");
            args.Add(Oid((await Run(["rev-parse", "--verify", $"{q.Search}^{{commit}}"], ct)).Trim()));
        }
        else if (q.Action == "pickable")
            args.AddRange(["--cherry-pick", "--right-only", "--no-merges", $"{Oid(q.Left)}...{Oid(q.Right)}"]);
        else if (q.Right != null)
            args.Add(Oid(q.Right));
        else if (q.Tips != null)
        {
            if (q.Tips.Length == 0)
                return new() { Commits = [] };
            if (q.Tips.Length > 4096)
                throw new RepositoryException("Too many history tips.");
            args.AddRange(q.Tips.Select(Oid));
        }
        else
            args.AddRange(["--exclude=refs/stash", "--all"]);
        if (!string.IsNullOrEmpty(q.Search) && q.Action == "content")
            args.Add($"-S{q.Search}");
        else if (!string.IsNullOrEmpty(q.Search) && q.Action != "sha")
            args.AddRange(["--fixed-strings", "-i", q.Action == "author" ? $"--author={q.Search}" : $"--grep={q.Search}"]);
        if (q.Path != null)
            args.AddRange(["--", q.Path]);

        string[] fields = (await Run([..args], ct)).Split('\0');
        List<Revision> commits = [];
        for (int i = 0; i + 10 < fields.Length && commits.Count < 200; i += 11)
            commits.Add(new(fields[i], fields[i + 1], fields[i + 2], fields[i + 3], fields[i + 4], fields[i + 5],
                fields[i + 6], ulong.Parse(fields[i + 7]), fields[i + 8], fields[i + 9], ulong.Parse(fields[i + 10])));
        return new() { Commits = commits, More = fields.Length > 2201 };
    }

    private async Task<Reply> FileHistoryAsync(Query q, CancellationToken ct, int limit = 10000)
    {
        var args = new List<string> { "log", "--no-show-signature", "--date-order", $"-{limit}", "--no-decorate",
            "--format=%x00%H%x00%P%x00%aN%x00%aE%x00%at%x00%s", "-z", "--follow", "--name-status" };
        if (q.Right != null)
            args.Add(Oid(q.Right));
        args.AddRange(["--", ValidatePath(q.Path)]);
        var parts = (await Run([..args], ct)).Split('\0');
        var versions = new List<FileRevision>();
        for (int i = 0; i + 8 < parts.Length;)
        {
            if (parts[i++].Length != 0)
                throw new RepositoryException("Unexpected Git history record.");
            var oid = parts[i++];
            var parent = parts[i++].Split(' ')[0];
            var author = parts[i++];
            var email = parts[i++];
            ulong.TryParse(parts[i++], out var time);
            var subject = parts[i++];
            if (parts[i].Length == 0)
                continue;
            var status = parts[i++].TrimStart('\n')[..1];
            var original = status is "R" or "C" ? parts[i++] : null;
            var path = parts[i++];
            versions.Add(new(oid, parent, author, email, time, subject, new(path, status, " ", original)));
        }
        return new() { Versions = versions };
    }

    private async Task<Reply> TreeAsync(Query q, CancellationToken ct)
    {
        var args = new List<string> { "ls-tree", "-z", Oid(q.Right) };
        if (q.Path != null)
            args.AddRange(["--", q.Action == "entry" ? q.Path : q.Path + "/"]);
        var entries = new List<TreeEntry>();
        foreach (var line in (await Run([..args], ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            var meta = line[..tab].Split(' ');
            entries.Add(new(line[(tab + 1)..], meta[1], meta[2]));
        }
        return new() { Entries = entries };
    }

    private static string Oid(string value)
    {
        if (value?.Length is not (40 or 64) || !value.All(Uri.IsHexDigit))
            throw new RepositoryException("Expected a full object ID.", -32602);
        return value;
    }

    private static string ValidatePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\0') || path.Split('/').Any(x => x is "" or "." or ".." or ".git"))
            throw new RepositoryException("Invalid repository path.", -32602);
        return path;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Git.Encoding.GetBytes(value)));

    private async Task<Reply> CompareAsync(Query q, CancellationToken ct)
    {
        if ((q.Left is { Length: 0 } && q.Right != null) || (q.Right is { Length: 0 } && q.Left != null))
        {
            var tip = Oid(q.Left is { Length: 0 } ? q.Right : q.Left);
            return new() { Changes = await GitChanges.CompareAsync(_git, q.Left is { Length: 0 } ? "" : tip, q.Right is { Length: 0 } ? "" : tip, q.Path, ct) };
        }
        var right = Oid(q.Right);
        if (q.Left != null)
            return new() { Changes = await GitChanges.CompareAsync(_git, Oid(q.Left), right, q.Path, ct) };
        var raw = await Run(["diff-tree", "--root", "--no-commit-id", "--name-status", "-r", "-z", right], ct);
        return new() { Changes = GitChanges.Compare(raw) };
    }

    private async Task<Reply> DiffAsync(Query q, CancellationToken ct)
    {
        var path = ValidatePath(q.Path);
        var args = new List<string> { "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--full-index" };
        Change change;
        if (q.Right != null)
        {
            change = (await CompareAsync(q with { Path = null }, ct)).Changes.Find(x => x.Path == path);
            if (q.Left is { Length: 0 })
                args.AddRange(["-R", Oid(q.Right)]);
            else if (q.Right is { Length: 0 })
                args.Add(Oid(q.Left));
            else if (q.Left == null)
                args = ["show", "--no-show-signature", "--format=", "--no-color", "--no-ext-diff", "--no-textconv", "--full-index", Oid(q.Right)];
            else
                args.AddRange([Oid(q.Left), Oid(q.Right)]);
        }
        else
        {
            if (q.Amend)
            {
                if (!q.Staged)
                    throw Invalid();
                var amend = await AmendIndexAsync(ct);
                change = amend.Changes.Find(x => x.Path == path);
                args.Add(amend.Text);
            }
            else
                change = GitChanges.Status(await StatusAsync(ct)).Find(x => x.Path == path);
            if (q.Staged)
                args.Add("--cached");
        }

        if (change == null)
            throw new RepositoryException("This file has changed. Refresh the repository.", -32010);

        bool untracked = change.Worktree == "?";
        if (untracked)
        {
            if (Directory.Exists(Path.Combine(_git.Root, path)))
                throw new RepositoryException("Open nested repositories separately.");
            args.Add("--no-index");
        }

        if (q.ContextLines is < 0 or > 1000000)
            throw new RepositoryException("Invalid number of context lines.");
        if (q.ContextLines > 0)
            args.Add($"--unified={q.ContextLines}");
        if (q.IgnoreWhitespace)
            args.AddRange(["--ignore-space-change", "--ignore-blank-lines"]);

        args.Add("--");
        if (untracked)
            args.Add("/dev/null");
        else if (change.OriginalPath != null)
            args.Add(change.OriginalPath);
        args.Add(path);
        var text = await _git.RunAsync([..args], ct, diffExit: untracked);
        return new() { Text = text, Fingerprint = Hash(text) };
    }

    public ValueTask DisposeAsync()
    {
        foreach (var w in _watchers)
            w.Dispose();
        _timer?.Dispose();
        return ValueTask.CompletedTask;
    }
}
