using System.Security.Cryptography;
using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession : IRepositorySession
{
    private Git _git;
    private string _id;
    private string _common;
    private string _gitDir;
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
        return method switch
        {
            "repo.refresh" => await RefreshAsync(cancellation),
            "history.page" => await HistoryAsync(query, cancellation),
            "history.compare" => await CompareAsync(query, cancellation),
            "history.detail" => new() { Text = await Run(["show", "--no-patch", "--format=fuller", Oid(query.Right)], cancellation) },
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
        var candidate = new Git(q.Path);
        string root = (await candidate.RunAsync(["rev-parse", "--show-toplevel"], ct)).TrimEnd('\n');
        if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(q.Path)) != root)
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
        if (_common != Path.Combine(root, ".git"))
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
        var stashes = await Run(["stash", "list", "--format=%gd %H %s", "-100"], ct);
        var records = status.Split('\0');
        var branch = records.First(x => x.StartsWith("# branch.head ", StringComparison.Ordinal))[14..];
        var head = records.First(x => x.StartsWith("# branch.oid ", StringComparison.Ordinal))[13..];
        string[] Lines(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var refs = Lines(await Run(["for-each-ref", "--format=%(refname)", "refs/heads", "refs/remotes", "refs/tags"], ct));
        return new()
        {
            RepoId = _id,
            Epoch = Interlocked.Read(ref _epoch),
            Head = head,
            Branch = branch,
            State = InProgress(),
            Changes = GitChanges.Status(status),
            Branches = refs.Where(x => !x.StartsWith("refs/tags/", StringComparison.Ordinal)).ToArray(),
            Tags = refs.Where(x => x.StartsWith("refs/tags/", StringComparison.Ordinal)).ToArray(),
            Remotes = Lines(await Run(["remote"], ct)),
            Stashes = Lines(stashes),
            Fingerprint = Hash(status + stashes)
        };
    }

    private Task<string> StatusAsync(CancellationToken ct)
        => Run(["status", "--porcelain=v2", "--branch", "-z", "-uall", "--ignore-submodules=dirty"], ct);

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
        var args = new List<string> { "log", "--all", "--topo-order", "--no-show-signature", "--decorate=short",
            "--format=%H%x00%P%x00%s%x00%an%x00%as%x00%D", "-z", "-201", $"--skip={q.Offset}" };
        if (!string.IsNullOrEmpty(q.Search))
            args.AddRange(["--fixed-strings", "-i", $"--grep={q.Search}"]);
        if (q.Path != null)
            args.AddRange(["--", q.Path]);

        string[] fields = (await Run([..args], ct)).Split('\0');
        List<Revision> commits = [];
        for (int i = 0; i + 5 < fields.Length && commits.Count < 200; i += 6)
            commits.Add(new(fields[i], fields[i + 1], fields[i + 2], fields[i + 3], fields[i + 4], fields[i + 5]));
        return new() { Commits = commits, More = fields.Length > 1201 };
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
            if (q.Left == null)
                args = ["show", "--format=", "--no-color", "--no-ext-diff", "--no-textconv", "--full-index", Oid(q.Right)];
            else
                args.AddRange([Oid(q.Left), Oid(q.Right)]);
        }
        else
        {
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
