namespace SourceGit.Contracts;

// Zero-based rows in the unified preview, including @@ headers. The missing
// newline annotation belongs to the preceding row. A side limits a split selection.
public sealed record LineSelection(int First, int Last, string Side);

public sealed partial record Query
{
    public LineSelection Selection { get; init; }
    public bool IncludeModified { get; init; }
    public bool IncludeUntracked { get; init; }
    public bool IncludeIgnored { get; init; }
}

public sealed partial record Reply
{
    public string[] AssumedUnchanged { get; init; }
}
