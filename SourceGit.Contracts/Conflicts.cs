namespace SourceGit.Contracts;

public sealed partial record Query
{
    // One decision per marker block, in the order shown in the merge editor.
    public string[] Resolutions { get; init; }
}

public sealed partial record Reply
{
    public ProgressInfo Progress { get; init; }
    public ConflictInfo Conflict { get; init; }
}

public sealed record ConflictSide(string Oid, string Subject, string Refs, string Author, string Email, ulong Time);
public sealed record ProgressInfo(ConflictSide Source, string Message, int Step, int Total, string Fingerprint);
public sealed record ConflictInfo(ConflictSide Mine, ConflictSide Theirs, int MarkerSize);

// Both the editor and the server must agree on the exact ranges being resolved.
// Base is equal to Separator for the two-sided (non-diff3) marker style.
public readonly record struct ConflictBlock(int Start, int Base, int Separator, int End)
{
    public static List<ConflictBlock> Parse(string[] lines, int markerSize)
    {
        if (markerSize < 1)
            return null;

        bool Marker(string line, char token)
        {
            if (line.Length < markerSize || line[0] != token ||
                (line.Length > markerSize && !char.IsWhiteSpace(line[markerSize])))
                return false;
            return !line.AsSpan(0, markerSize).ContainsAnyExcept(token);
        }

        var result = new List<ConflictBlock>();
        int start = -1, ancestor = -1, separator = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (Marker(line, '<'))
            {
                if (start >= 0)
                    return null;
                start = i;
            }
            else if (Marker(line, '>'))
            {
                if (separator < 0)
                    return null;
                result.Add(new(start, ancestor < 0 ? separator : ancestor, separator, i));
                start = ancestor = separator = -1;
            }
            else if (start >= 0 && Marker(line, '|'))
            {
                if (ancestor >= 0 || separator >= 0)
                    return null;
                ancestor = i;
            }
            else if (start >= 0 && Marker(line, '=') && line.AsSpan(markerSize).Trim().IsEmpty)
            {
                if (separator >= 0)
                    return null;
                separator = i;
            }
        }
        return start < 0 ? result : null;
    }
}
