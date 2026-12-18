using System.Text;
using System.Text.RegularExpressions;
using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    private Task<Reply> ReadMediaAsync(string method, Query q, CancellationToken ct) => method switch
    {
        "media.read" => ReadFileAsync(q, ct),
        "media.patch" => RevisionPatchAsync(q, ct),
        "media.blame" => BlameAsync(q, ct),
        "media.activity" => ActivityAsync(q, ct),
        // The configured signature verifier can perform keyserver lookups.
        "media.signature" when _network => SignatureAsync(q, ct),
        "media.contains" => ContainingRefsAsync(q, ct),
        _ => throw new RepositoryException("Unsupported media query.", -32601),
    };

    // An OID selects a tree. Without it, staged selects the index and the
    // default selects a tracked or visible untracked regular worktree file.
    private async Task<Reply> ReadFileAsync(Query q, CancellationToken ct)
    {
        var path = ValidatePath(q.Path);
        if (q.Action is not (null or "size" or "export") || (q.Staged && q.Right != null))
            throw Invalid();
        int limit = q.Action == "export" ? MediaLimits.Export : MediaLimits.Preview;
        bool ReadContent(long length)
        {
            if (q.Action == "export" && length > limit)
                throw new RepositoryException("File exceeds the export limit.", -32030);
            return q.Action != "size" && length <= limit;
        }

        long size;
        byte[] data = null;
        if (q.Right != null || q.Staged)
        {
            var spec = q.Staged ? $":0:{path}" : $"{Oid(q.Right)}:{path}";
            size = long.Parse(await Run(["cat-file", "-s", spec], ct));
            if (ReadContent(size))
                data = await _git.RunBytesAsync(["cat-file", "blob", spec], ct, limit);
        }
        else
        {
            var listing = await Run(["ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", path], ct);
            if (!listing.Split('\0').Contains(path))
                throw new RepositoryException("File is not in this worktree.");
            await using var stream = WorktreeFile.Open(_git.Root, path);
            size = stream.Length;
            if (ReadContent(size))
                data = await WorktreeFile.ReadAsync(stream, limit, ct);
        }
        if (data != null && size != data.Length)
            throw new RepositoryException("File changed during preview.", -32010);
        return new() { Data = data, Size = size };
    }

    private async Task<Reply> RevisionPatchAsync(Query q, CancellationToken ct)
    {
        List<string> args = q.Left == null ? ["show", "--no-show-signature", "--format=", "--root"] : ["diff"];
        args.AddRange(["--binary", "--no-color", "--no-ext-diff", "--no-textconv"]);
        if (q.Left != null)
            args.Add(q.Left.Length == 0 ? "-R" : Oid(q.Left));
        if (q.Right?.Length != 0 || string.IsNullOrEmpty(q.Left))
            args.Add(Oid(q.Right));
        args.Add("--");
        if (q.Paths != null)
        {
            if (q.Paths.Length is 0 or > 4096)
                throw Invalid();
            args.AddRange(q.Paths.Select(ValidatePath));
        }
        var data = await _git.RunBytesAsync([..args], ct, MediaLimits.Export);
        return new() { Data = data, Size = data.Length };
    }

    private async Task<Reply> SignatureAsync(Query q, CancellationToken ct)
    {
        var oid = Oid(q.Right);
        var config = await ReadToolConfigAsync([], @"^gpg\.ssh\.allowedsignersfile$", ct);
        List<string> args = [];
        if (string.IsNullOrEmpty(config.GetValueOrDefault("gpg.ssh.allowedsignersfile")))
            args.AddRange(["-c", "gpg.ssh.allowedSignersFile=/dev/null"]);
        args.AddRange(["show", "--no-show-signature", "--no-patch", "--no-notes", "--no-decorate",
            "--format=%G?%x00%GS%x00%GK", oid, "--"]);
        var fields = (await Run([..args], ct)).TrimEnd('\n').Split('\0');
        if (fields.Length != 3 || fields[0].Length != 1 || !"NGBUXYRE".Contains(fields[0][0]))
            throw new RepositoryException("Unexpected signature verification result.");
        return new() { Signature = new(fields[0], fields[1], fields[2]) };
    }

    private async Task<Reply> ContainingRefsAsync(Query q, CancellationToken ct)
    {
        var names = await Run(["for-each-ref", "--format=%(refname)", "--contains", Oid(q.Right),
            "refs/heads", "refs/remotes", "refs/tags"], ct);
        return new() { RefNames = names.Split('\n', StringSplitOptions.RemoveEmptyEntries) };
    }

    private async Task<Reply> ActivityAsync(Query q, CancellationToken ct)
    {
        const int page = 10000, maximum = 200000;
        if (q.Offset is < 0 or >= maximum)
            throw Invalid();
        var count = Math.Min(page, maximum - q.Offset);
        List<string> args = ["log", "--date-order", "--no-show-signature", "--no-decorate", "-z",
            "--format=%ct%x00%aN%x00%aE", $"--skip={q.Offset}", $"-{count + 1}"];
        if (q.Right == null)
            args.AddRange(["--branches", "--remotes"]);
        else
            args.Add(Oid(q.Right));
        var fields = (await Run([..args], ct)).Split('\0');
        var activity = new List<CommitActivity>();
        for (int i = 0; i + 2 < fields.Length && activity.Count < count; i += 3)
            activity.Add(new(fields[i + 1], fields[i + 2], long.Parse(fields[i])));
        return new() { Activity = activity, More = q.Offset + count < maximum && fields.Length > count * 3 + 1 };
    }

    private async Task<Reply> BlameAsync(Query q, CancellationToken ct)
    {
        var oid = Oid(q.Right);
        var path = ValidatePath(q.Path);
        List<string> args = ["-c", "core.quotePath=false", "blame", "--porcelain", "--no-textconv"];
        if (q.IgnoreWhitespace)
            args.Add("-w");
        args.AddRange([oid, "--", path]);
        var bytes = await _git.RunBytesAsync([..args], ct);
        if (bytes.Contains((byte)0))
            return new() { State = "binary" };

        string porcelain;
        try { porcelain = Git.Encoding.GetString(bytes); }
        catch (DecoderFallbackException) { return new() { State = "binary" }; }

        var result = await FileHistoryAsync(q, ct, 2);
        var groups = new List<BlameGroup>();
        var commits = new Dictionary<string, BlameGroup>();
        var content = new StringBuilder();
        string current = null, author = null, file = null;
        ulong time = 0;
        // --porcelain emits a header for each line and metadata only once
        // per commit, plus filename updates when an origin path changes.
        foreach (var line in porcelain.Split('\n'))
        {
            if (current == null)
            {
                if (line.Length == 0)
                    continue;
                current = Oid(line.Split(' ', 2)[0]);
                commits.TryGetValue(current, out var previous);
                author = previous?.Author;
                file = previous?.Path;
                time = previous?.Time ?? 0;
            }
            else if (line.StartsWith("author ", StringComparison.Ordinal))
                author = line[7..];
            else if (line.StartsWith("author-time ", StringComparison.Ordinal))
                time = ulong.Parse(line.AsSpan(12));
            else if (line.StartsWith("filename ", StringComparison.Ordinal))
            {
                file = line[9..];
                if (file.StartsWith('"') && file.EndsWith('"'))
                    file = Regex.Unescape(file[1..^1]);
            }
            else if (line.StartsWith('\t'))
            {
                if (groups.Count > 0)
                    content.Append('\n');
                content.Append(line.AsSpan(1).TrimEnd('\r'));
                if (groups.Count > 0 && groups[^1].Oid == current && groups[^1].Path == file)
                    groups[^1] = groups[^1] with { Lines = groups[^1].Lines + 1 };
                else
                {
                    var group = new BlameGroup(current, ValidatePath(file), author, time, 1);
                    groups.Add(group);
                    commits[current] = group;
                }
                current = null;
            }
        }
        return result with { Text = content.ToString(), Blame = groups };
    }
}
