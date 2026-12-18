using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    // Resolve both halves of a rename from the pinned comparison. No client
    // supplied original path or "delete this path" flag is accepted.
    private async Task<(string, Command, string)> RestoreComparisonAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        var source = q.Target switch
        {
            "left" => Oid(q.Left),
            "right" => Oid(q.Right),
            _ => throw Invalid()
        };
        if (q.Paths is not { Length: >= 1 and <= 512 } || q.Paths.Distinct().Count() != q.Paths.Length)
            throw Invalid();

        var compared = await GitChanges.CompareAsync(_git, Oid(q.Left), Oid(q.Right), null, ct);
        var requested = new HashSet<string>();
        foreach (var path in q.Paths)
        {
            ValidatePath(path);
            var change = compared.Find(c => c.Path == path) ?? throw Stale();
            requested.Add(path);
            if (change.Index == "R")
                requested.Add(ValidatePath(change.OriginalPath));
        }

        var tree = await Run(["ls-tree", "-z", source, "--", .. requested], ct);
        var blobs = new HashSet<string>();
        foreach (var line in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            var path = line[(tab + 1)..];
            if (line[..tab].Split(' ')[1] != "blob" || !requested.Contains(path))
                throw Invalid();
            blobs.Add(path);
        }

        var index = (await Run(["ls-files", "-z"], ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        foreach (var entry in index)
        {
            for (var end = entry.IndexOf('/'); end >= 0; end = entry.IndexOf('/', end + 1))
                if (requested.Contains(entry[..end]))
                    throw Invalid();
        }
        var paths = new List<string>();
        var review = new List<string> { $"[{info.Branch}] Restore working tree and index from {source}" };
        foreach (var path in requested)
        {
            CheckScope(path, info.Changes);
            var full = Path.Combine(_git.Root, path);
            if (info.Submodules.Any(m => m.Path == path) ||
                (!index.Contains(path) && (File.Exists(full) || new FileInfo(full).LinkTarget != null)))
                throw Invalid();
            // Git can replace an indexed file or a symlink when restoring a descendant.
            for (var end = path.IndexOf('/'); end >= 0; end = path.IndexOf('/', end + 1))
            {
                var parent = path[..end];
                var parentPath = Path.Combine(_git.Root, parent);
                if (index.Contains(parent) || File.Exists(parentPath) || new FileInfo(parentPath).LinkTarget != null)
                    throw Invalid();
            }

            if (!blobs.Contains(path) && !index.Contains(path))
                continue;
            paths.Add(path);
            var label = new Change(path, blobs.Contains(path) ? "M" : "D", " ").Label;
            review.Add(label);
        }
        if (paths.Count == 0)
            throw new RepositoryException("The selected paths are already absent.");
        proof += Hash(await Run(["diff", "--binary", "--no-ext-diff", "--no-textconv", "--", .. paths], ct));
        proof += Hash(string.Join('\0', paths));
        return (proof, new(["restore", $"--source={source}", "--staged", "--worktree", "--", .. paths]),
            string.Join('\n', review));
    }
}
