namespace SourceGit.Contracts;

public static class MediaLimits
{
    public const int Preview = 8 * 1024 * 1024;
    public const int Export = 32 * 1024 * 1024;
}

public sealed record BlameGroup(string Oid, string Path, string Author, ulong Time, int Lines);
public sealed record SignatureInfo(string Status, string Signer, string Key);
public sealed record CommitActivity(string Author, string Email, long Time);

public sealed partial record Reply
{
    public byte[] Data { get; init; }
    public long Size { get; init; }
    public SignatureInfo Signature { get; init; }
    public string[] RefNames { get; init; }
    public List<BlameGroup> Blame { get; init; }
    public List<CommitActivity> Activity { get; init; }
}
