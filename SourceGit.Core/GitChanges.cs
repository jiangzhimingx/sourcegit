using SourceGit.Contracts;

namespace SourceGit.Core;

public static class GitChanges
{
    // -z keeps tabs, newlines and literal " -> " inside filenames unambiguous.
    public static List<Change> Compare(string output)
    {
        var parts = output.Split('\0');
        var result = new List<Change>();
        for (var i = 0; i < parts.Length - 1;)
        {
            string state = parts[i++][..1];
            string original = state is "R" or "C" ? parts[i++] : null;
            result.Add(new(parts[i++], state, " ", original));
        }
        return result;
    }

    public static List<Change> Status(string output)
    {
        var changes = new List<Change>();
        var entries = output.Split('\0');
        for (var i = 0; i < entries.Length - 1; i++)
        {
            var line = entries[i];
            if (line[0] == '?')
            {
                changes.Add(new(line[2..], " ", "?"));
                continue;
            }
            int fields = line[0] switch { '1' => 9, '2' => 10, 'u' => 11, _ => 0 };
            if (fields == 0)
                continue;
            var values = line.Split(' ', fields);
            var xy = values[1].Replace('.', ' ');
            changes.Add(new(values[^1], xy[..1], xy[1..], line[0] == '2' ? entries[++i] : null));
        }
        return changes;
    }

    public static async Task<List<Change>> CompareAsync(string gitPath, string root, string left, string right,
        string path, CancellationToken ct)
    {
        var args = new List<string> { "diff", "--name-status", "--no-ext-diff", "--no-textconv", "-z" };
        args.Add(string.IsNullOrEmpty(left) ? "-R" : left);
        if (!string.IsNullOrEmpty(right))
            args.Add(right);
        args.Add("--");
        if (!string.IsNullOrEmpty(path))
            args.Add(path);
        return Compare(await new Git(root, gitPath).RunAsync([..args], ct));
    }
}
