namespace SourceGit.Contracts;

public sealed record LfsStatus(string Version, bool Installed, bool Filtered, string[] Patterns);
public sealed record LfsLock(string Id, string Path, string Owner, bool IsMine);

public sealed partial record Query
{
    public string LfsPattern { get; init; }
    public bool LfsFilename { get; init; }
    public string[] LfsLockIds { get; init; }
}

public sealed partial record Reply
{
    public LfsStatus Lfs { get; init; }
    public List<LfsLock> LfsLocks { get; init; }
}
