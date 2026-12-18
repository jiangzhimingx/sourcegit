namespace SourceGit.Contracts;

public sealed partial record Query
{
    public RefOptions Ref { get; init; }
}

// Options shared by the native branch, tag, stash and revision dialogs.
// The server validates each selection and constructs the Git arguments.
public sealed record RefOptions
{
    public string[] Names { get; init; }
    public string Mode { get; init; }
    public bool Checkout { get; init; }
    public bool AutoStash { get; init; }
    public bool DiscardChanges { get; init; }
    public bool Annotated { get; init; }
    public bool Sign { get; init; }
    public bool RestoreIndex { get; init; }
    public bool IncludeUntracked { get; init; }
    public bool NoCommit { get; init; }
    public bool NoVerify { get; init; }
    public bool AppendSource { get; init; }
    public int Mainline { get; init; }
}
