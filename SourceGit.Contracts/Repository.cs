namespace SourceGit.Contracts;

public sealed record Change(string Path, string Index, string Worktree, string OriginalPath = null, bool IsUnmerged = false)
{
    public bool IsStaged => !IsUnmerged && Index is not (" " or "?" or "." or "");
    public bool IsUnstaged => IsUnmerged || Worktree is not (" " or "." or "");
    public string Label => $"{Index}{Worktree}  {Display(OriginalPath)}{(OriginalPath == null ? "" : " → ")}{Display(Path)}";

    private static string Display(string path) => path?.Replace("\n", "↵").Replace("\t", "⇥").Replace("\r", "␍");
}

public sealed record Revision(string Oid, string Parents, string Subject, string Author, string Date, string Refs,
    string Email, ulong AuthorTime, string Committer, string CommitterEmail, ulong CommitterTime)
{
    public string ShortId => Oid[..Math.Min(10, Oid.Length)];
    public string Description => $"{ShortId}   {Author}   {Date}   {Refs}";
}

public sealed record Reference(string Name, string Oid, string Upstream, ulong Time,
    bool Annotated = false, string Creator = null, string Subject = null);
public sealed record TreeEntry(string Path, string Type, string Oid);
public sealed record FileRevision(string Oid, string Parent, string Author, string Email, ulong Time, string Subject, Change Change);
public sealed record ModuleInfo(string Name, string Path, string Oid, string Url, string Branch, string Status);
public sealed record WorktreeInfo(string Path, string RelativePath, string Head, string Branch, bool Bare, bool Detached, bool Locked);
public sealed record RemoteFolder(string Name, bool IsRepository);
public sealed record StashEntry(string Name, string Oid, string Parents, ulong Time, string Message);

public sealed partial record Query
{
    public int Version { get; init; }
    public string RepoId { get; init; }
    public string Path { get; init; }
    public string Module { get; init; }
    public string Destination { get; init; }
    public string SourceRef { get; init; }
    public string Url { get; init; }
    public bool Track { get; init; }
    public bool Force { get; init; }
    public bool Initialize { get; init; }
    public bool Bare { get; init; }
    public bool Recursive { get; init; }
    public bool UseRemote { get; init; }
    public string[] Paths { get; init; }
    public string Left { get; init; }
    public string Right { get; init; }
    public bool Staged { get; init; }
    public bool Write { get; init; }
    public bool Network { get; init; }
    public bool DateOrder { get; init; }
    public bool FirstParent { get; init; }
    public bool Reflog { get; init; }
    public bool Simplify { get; init; }
    public string[] Tips { get; init; }
    public int ContextLines { get; init; }
    public bool IgnoreWhitespace { get; init; }
    public int Offset { get; init; }
    public string Search { get; init; }
    public string Action { get; init; }
    public string Target { get; init; }
    public string Message { get; init; }
    public string OperationId { get; init; }
    public string Ticket { get; init; }
    public string Expected { get; init; }
    public int? Hunk { get; init; }
}

public sealed partial record Reply
{
    public int Version { get; init; }
    public string RepoId { get; init; }
    public string Root { get; init; }
    public string Parent { get; init; }
    public bool IsRepository { get; init; }
    public bool Bare { get; init; }
    public List<ModuleInfo> Submodules { get; init; }
    public List<WorktreeInfo> Worktrees { get; init; }
    public List<RemoteFolder> Folders { get; init; }
    public string Branch { get; init; }
    public string Head { get; init; }
    public string State { get; init; }
    public string Text { get; init; }
    public string Ticket { get; init; }
    public string OperationId { get; init; }
    public string Fingerprint { get; init; }
    public List<Change> Changes { get; init; }
    public List<FileRevision> Versions { get; init; }
    public List<Revision> Commits { get; init; }
    public List<Reference> References { get; init; }
    public List<TreeEntry> Entries { get; init; }
    public List<StashEntry> StashEntries { get; init; }
    public string[] Remotes { get; init; }
    public string[] Capabilities { get; init; }
    public int UncommittedChanges { get; init; }
    public long Epoch { get; init; }
    public bool More { get; init; }
}

public interface IRepositorySession : IAsyncDisposable
{
    event Action Changed;
    Task<Reply> CallAsync(string method, Query query, CancellationToken cancellation = default);
}

public sealed class RepositoryException(string message, int code = -32020) : Exception(message)
{
    public int Code { get; } = code;
}
