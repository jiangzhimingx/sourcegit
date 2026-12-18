namespace SourceGit.Contracts;

public sealed partial record Query
{
    public SyncOptions Sync { get; init; }
}

public sealed record SyncOptions
{
    public bool AllRemotes { get; init; }
    public bool InitialFetch { get; init; }
    public bool NoTags { get; init; }
    public bool ResetPushUrl { get; init; }
    public bool UseRebase { get; init; }
    public bool AutoStash { get; init; }
    public bool DiscardChanges { get; init; }
    public bool AllTags { get; init; }
    public bool CheckSubmodules { get; init; }
    public bool NoVerify { get; init; }
    public bool DisableAutoFetch { get; init; }
}

public sealed partial record Reply
{
    public List<RemoteInfo> RemoteDetails { get; init; }
    public List<BranchTracking> Tracking { get; init; }
}

public sealed record BranchTracking(string Name, string PushRemote, string MergeRef, int Ahead, int Behind, string Commits);

public sealed record RemoteInfo(string Name, string Url, string PushUrl, bool DisableAutoFetch)
{
    // Shared by the editor and server. Paths are always interpreted by Git on
    // the server. Do not probe the desktop or accept external transport helpers.
    public static bool IsSupportedUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value[0] == '-' ||
            value.Any(char.IsControl) || value.Contains('?') || value.Contains('#') || value.Contains('\\'))
            return false;
        if (value.StartsWith('/') || value.StartsWith("./", StringComparison.Ordinal) ||
            value.StartsWith("../", StringComparison.Ordinal))
            return true;

        if (value.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("https" or "http" or "git" or "ssh" or "file") ||
                value.Any(char.IsWhiteSpace) || uri.Host.StartsWith('-'))
                return false;
            if (uri.Scheme == "file")
                return uri.IsLoopback && uri.UserInfo.Length == 0;
            return uri.Host.Length > 0 && (uri.UserInfo.Length == 0 ||
                (uri.Scheme == "ssh" && IsPart(uri.UserInfo)));
        }

        // SCP-style [user@]host:path. A double colon selects a remote helper.
        var colon = value.IndexOf(':');
        if (colon <= 0 || colon == value.Length - 1 || value[colon + 1] == ':')
            return false;
        var parts = value[..colon].Split('@');
        return parts.Length <= 2 && parts.All(IsPart) && !value[(colon + 1)..].Contains('@');

        static bool IsPart(string part) => part.Length > 0 && !part.StartsWith('-') &&
            part.All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '-');
    }
}
