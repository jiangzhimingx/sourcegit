namespace SourceGit.Contracts;

public sealed record FlowSettings(string Production, string Development, string Feature, string Release, string Hotfix, string Tag);
public sealed record ToolState(FlowSettings Flow, string[] Bisect);
public sealed record RebaseStep(string Oid, string Action, string Message);
public sealed record Tracker(string Name, string Pattern, string Url, bool Shared);
public sealed record RepositoryOptions(Dictionary<string, string> Config, string Settings, Tracker[] Trackers);

public sealed partial record Query
{
    public bool TrustDirectory { get; init; }
    public bool Amend { get; init; }
    public bool SignOff { get; init; }
    public bool ResetAuthor { get; init; }
    public bool NoVerify { get; init; }
    public bool AllowEmpty { get; init; }
    public bool ThreeWay { get; init; }
    public byte[] Patch { get; init; }
    public FlowSettings Flow { get; init; }
    public string FlowType { get; init; }
    public bool FlowRebase { get; init; }
    public bool FlowSquash { get; init; }
    public bool FlowKeep { get; init; }
    public RebaseStep[] Steps { get; init; }
    public RepositoryOptions Options { get; init; }
}

public sealed partial record Reply
{
    public ToolState Tools { get; init; }
    public string[] Messages { get; init; }
    public RepositoryOptions Options { get; init; }
}
