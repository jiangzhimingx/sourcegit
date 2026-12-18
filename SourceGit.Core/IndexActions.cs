using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    private async Task<Reply> AmendIndexAsync(CancellationToken ct)
    {
        var family = (await Run(["rev-list", "-1", "--parents", "HEAD"], ct)).Trim().Split(' ');
        var parent = family.Length > 1 ? Oid(family[1]) : (await Run(["hash-object", "-t", "tree", "--stdin"], ct)).Trim();
        var diff = await Run(["diff", "--no-ext-diff", "--no-textconv", "--cached", "-M", "-z", "--name-status", parent, "--"], ct);
        return new() { Changes = GitChanges.Compare(diff), Head = family[0], Text = parent };
    }

    private async Task<Reply> ReadIndexAsync(string method, Query q, CancellationToken ct)
    {
        if (method == "index.amend")
            return await AmendIndexAsync(ct);
        if (method == "index.assumed")
        {
            var files = await Run(["ls-files", "-v", "-z"], ct);
            return new() { AssumedUnchanged = files.Split('\0').Where(x => x.StartsWith("h ", StringComparison.Ordinal))
                .Select(x => x[2..]).ToArray() };
        }
        if (method != "index.patch")
            throw Invalid();

        var selected = IndexPaths(q);
        var amend = q.Amend && q.Staged ? await AmendIndexAsync(ct) : null;
        var changes = amend?.Changes ?? GitChanges.Status(await StatusAsync(ct));
        var tracked = new List<string>();
        var untracked = new List<string>();
        string[] args = ["diff", "--no-color", "--no-ext-diff", "--no-textconv", "--binary", "--full-index",
            "--src-prefix=a/", "--dst-prefix=b/"];
        foreach (var path in selected)
        {
            var change = CurrentChange(changes, path, q.Staged);
            if (change.Worktree == "?")
            {
                // --no-index follows a directory recursively, even with literal pathspecs.
                CheckIndexScope(path, changes);
                untracked.Add(path);
            }
            else
            {
                tracked.Add(path);
                if ((q.Staged ? change.Index : change.Worktree) == "R")
                    tracked.Add(change.OriginalPath);
            }
        }
        using var patch = new MemoryStream();
        if (tracked.Count > 0)
        {
            if (q.Staged)
                args = amend != null ? [..args, "--cached", amend.Text] : [..args, "--cached"];
            patch.Write(await _git.RunBytesAsync([..args, "--", ..tracked], ct, MediaLimits.Export));
        }
        foreach (var path in untracked)
            patch.Write(await _git.RunBytesAsync([..args, "--no-index", "--", "/dev/null", path],
                ct, MediaLimits.Export - (int)patch.Length, diffExit: true));
        return new() { Data = patch.ToArray(), Size = patch.Length };
    }

    private static string[] IndexPaths(Query q)
    {
        var paths = q.Paths ?? [ValidatePath(q.Path)];
        if (paths.Length is 0 or > 512 || q.Paths != null && q.Path != null ||
            paths.Distinct().Count() != paths.Length)
            throw Invalid();
        foreach (var path in paths)
            ValidatePath(path);
        return paths;
    }

    private static Change CurrentChange(List<Change> changes, string path, bool staged)
    {
        var change = changes.Find(x => x.Path == path && (staged ? x.IsStaged : x.IsUnstaged));
        if (change == null)
            throw Stale();
        if (change.IsUnmerged)
            throw Invalid();
        return change;
    }

    private async Task<(string, Command, string)> PrepareIndexAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        if (q.Hunk != null || q.Right != null || q.Left != null || q.IgnoreWhitespace || q.Target != null || q.Patch != null ||
            q.Message != null && q.Action != "index-ignore" ||
            q.Destination != null && q.Action is not ("index-rename" or "index-ignore"))
            throw Invalid();

        if (q.Action is "index-stage-lines" or "index-unstage-lines" or "index-discard-lines")
            return await PrepareLinesAsync(q, info, proof, ct);

        if (q.Selection != null)
            throw Invalid();
        if (q.Expected != null && q.Expected != info.Fingerprint)
            throw Stale();
        if (q.Action is "index-discard" or "index-discard-all")
            return await PrepareDiscardAsync(q, info, proof, ct);
        if (q.Action == "index-ignore")
            return await PrepareIgnoreAsync(q, info, proof, ct);

        var paths = IndexPaths(q);
        var listing = await Run(["ls-files", "-v", "--stage", "-z", "--", ..paths], ct);
        proof += Hash(listing);
        var tracked = new Dictionary<string, string>();
        foreach (var entry in listing.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0 || !entry[..tab].EndsWith(" 0", StringComparison.Ordinal) ||
                !tracked.TryAdd(entry[(tab + 1)..], entry[..tab]))
                throw Invalid();
        }
        var modeChanges = new StringBuilder();
        var description = new StringBuilder($"[{info.Branch}] {q.Action}");
        foreach (var path in paths)
        {
            CheckIndexScope(path, info.Changes);
            var change = info.Changes.Find(x => x.Path == path);
            if (change?.IsUnmerged == true || info.Submodules.Exists(x => x.Path == path))
                throw Invalid();
            var entry = tracked.GetValueOrDefault(path);
            if (entry == null)
            {
                if (q.Action != "index-rename" || change?.Worktree != "?")
                    throw Invalid();
            }
            else if (entry[0] != (q.Action == "index-unassume" ? 'h' : 'H') ||
                entry.StartsWith("H 160000 ", StringComparison.Ordinal))
                throw Invalid();

            if (q.Action is "index-executable" or "index-normal")
            {
                // update-index --chmod would also stage unstaged file contents.
                // Keep the current index blob and replace just its mode.
                var parts = entry.Split(' ');
                if (parts[1] is not ("100644" or "100755"))
                    throw Invalid();
                var mode = q.Action == "index-executable" ? "100755" : "100644";
                modeChanges.Append($"{mode} {Oid(parts[2])}\t{path}\0");
            }
            proof += await WorktreeProofAsync(path, ct);
            description.Append('\n').Append(DisplayIndexPath(path));
        }

        Command command;
        if (q.Action == "index-rename")
        {
            if (paths.Length != 1)
                throw Invalid();
            var source = paths[0];
            var dest = ValidatePath(q.Destination);
            CheckIndexScope(dest, info.Changes);
            var from = Path.Combine(_git.Root, source);
            var to = Path.Combine(_git.Root, dest);
            if (!File.Exists(from) || Path.Exists(to) || new FileInfo(to).LinkTarget != null ||
                !Directory.Exists(Path.GetDirectoryName(to)) ||
                (await Run(["ls-files", "-z", "--", dest], ct)).Length > 0)
                throw Invalid();
            description.Append(" → ").Append(DisplayIndexPath(dest));
            command = tracked.ContainsKey(source)
                ? new(["mv", "--", source, dest])
                : new(null, Execute: _ =>
                {
                    _git.Identity.Verify();
                    CheckIndexScope(source, info.Changes);
                    CheckIndexScope(dest, info.Changes);
                    using var sourceDir = WorktreeFile.OpenDirectory(_git.Root, Path.GetDirectoryName(source));
                    using var targetDir = WorktreeFile.OpenDirectory(_git.Root, Path.GetDirectoryName(dest));
                    File.Move(PinnedName(sourceDir, source), PinnedName(targetDir, dest));
                    return Task.CompletedTask;
                });
        }
        else
        {
            if (q.Action == "index-untrack")
                await Run(["rm", "--cached", "--dry-run", "--", ..paths], ct);
            command = q.Action switch
            {
                "index-assume" => new(["update-index", "--assume-unchanged", "--", ..paths]),
                "index-unassume" => new(["update-index", "--no-assume-unchanged", "--", ..paths]),
                "index-untrack" => new(["rm", "--cached", "--", ..paths]),
                "index-executable" or "index-normal" => new(["update-index", "-z", "--index-info"], modeChanges.ToString()),
                _ => throw Invalid(),
            };
        }
        return (proof, command, description.ToString());
    }

    private static string DisplayIndexPath(string path)
        => path.Replace("\r", "␍").Replace("\n", "↵").Replace("\t", "⇥");

    private static string PinnedName(SafeFileHandle directory, string path)
        => $"/proc/self/fd/{directory.DangerousGetHandle()}/{Path.GetFileName(path)}";

    private static void CheckIndexParents(string root, string path)
    {
        for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
        {
            var parent = Path.Combine(root, path[..i]);
            if (new DirectoryInfo(parent).LinkTarget != null || File.Exists(parent) || Path.Exists(Path.Combine(parent, ".git")))
                throw Invalid();
        }
    }

    private void CheckIndexScope(string path, List<Change> changes)
    {
        ValidatePath(path);
        CheckIndexParents(_git.Root, path);
        CheckScope(path, changes);
    }

    private async Task<string> WorktreeProofAsync(string path, CancellationToken ct)
    {
        // Status alone cannot distinguish successive edits or ignored files.
        var full = Path.Combine(_git.Root, path);
        if (new FileInfo(full).LinkTarget is { } link)
            return Hash("link " + link);
        if (!File.Exists(full))
            return Hash("missing");
        var digest = await WorktreeFile.HashAsync(_git.Root, path, ct);
        var mode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(full);
        return Hash(mode + digest);
    }

    private async Task<(string, Command, string)> PrepareDiscardAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        var all = q.Action == "index-discard-all";
        if (q.Staged || all && (q.Path != null || q.Paths != null) ||
            !all && (q.IncludeModified || q.IncludeUntracked || q.IncludeIgnored))
            throw Invalid();

        var restore = new HashSet<string>();
        var clean = new HashSet<string>();
        var intent = new HashSet<string>();
        var selection = all
            ? info.Changes.Where(x => x.Worktree == "?" ? q.IncludeUntracked : q.IncludeModified)
            : IndexPaths(q).Select(path => CurrentChange(info.Changes, path, false));
        foreach (var change in selection)
        {
            if (change.IsUnmerged || info.Submodules.Exists(x => x.Path == change.Path))
                throw Invalid();
            if (change.Worktree == "?")
                clean.Add(change.Path);
            else if (!all && change.Worktree == "A" && !change.IsStaged)
                intent.Add(change.Path);
            else
            {
                restore.Add(change.Path);
                if (all && change.Index == "R")
                    restore.Add(change.OriginalPath);
                // Do not overwrite a new, untracked (possibly ignored) file
                // that appeared at the source of a staged delete or rename.
                var removed = change.Index == "D" ? change.Path : change.Index == "R" ? change.OriginalPath : null;
                if (all && removed != null && Path.Exists(Path.Combine(_git.Root, removed)))
                    throw new RepositoryException("An untracked file occupies the original path. Resolve it before discarding.");
            }
        }
        if (q.IncludeIgnored)
        {
            var ignored = await Run(["ls-files", "--others", "--ignored", "--exclude-standard", "-z"], ct);
            foreach (var path in ignored.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                clean.Add(path);
        }
        if (restore.Count + clean.Count + intent.Count == 0)
            throw new RepositoryException("No matching files to discard.");
        if (restore.Count + clean.Count + intent.Count > 10000 || restore.Concat(intent).Sum(Git.Encoding.GetByteCount) > 1024 * 1024 ||
            restore.Overlaps(clean))
            throw new RepositoryException("Select a smaller group of files to discard.");

        var review = new StringBuilder($"[{info.Branch}] Discard changes permanently");
        var fingerprints = new StringBuilder();
        foreach (var path in restore.Concat(intent).Concat(clean))
        {
            CheckIndexScope(path, info.Changes);
            fingerprints.Append(Hash(path)).Append(await WorktreeProofAsync(path, ct));
            var operation = clean.Contains(path) || intent.Contains(path) || info.Head == "(initial)" && all ?
                "Delete" : all ? "Restore index and worktree to HEAD" : "Restore from index";
            review.Append($"\n{operation} · {DisplayIndexPath(path)}");
        }

        // Never run 'clean -d' or 'reset --hard'. Only the exact files in the
        // confirmation can be affected, including when a directory is ignored.
        async Task DiscardAsync(CancellationToken token)
        {
            if (restore.Count > 0)
            {
                string[] args = !all ? ["restore", "--worktree"] :
                    info.Head == "(initial)" ? ["rm", "--force"] : ["restore", "--staged", "--worktree", "--source=" + Oid(info.Head)];
                await _git.RunAsync([..args, "--", ..restore], token, write: true);
            }
            // Restoring an intent-to-add path would leave an empty file behind.
            if (intent.Count > 0)
                await _git.RunAsync(["rm", "--force", "--", ..intent], token, write: true);
            foreach (var path in clean)
            {
                token.ThrowIfCancellationRequested();
                _git.Identity.Verify();
                CheckIndexParents(_git.Root, path);
                using var directory = WorktreeFile.OpenDirectory(_git.Root, Path.GetDirectoryName(path));
                File.Delete(PinnedName(directory, path));
            }
        }

        return (proof + Hash(fingerprints.ToString()), new(null, Execute: DiscardAsync), review.ToString());
    }

    private async Task<(string, Command, string)> PrepareIgnoreAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        var path = ValidatePath(q.Path);
        if (q.Paths != null || q.Message?.Length is not (> 0 and <= 4096) || q.Message.Any(char.IsControl) ||
            CurrentChange(info.Changes, path, false).Worktree != "?")
            throw Invalid();
        CheckIndexScope(path, info.Changes);
        var file = q.Destination;
        var local = file == ".git/info/exclude";
        var root = local ? _common : _git.Root;
        var relative = local ? "info/exclude" : ValidatePath(file);
        const string ignore = ".gitignore";
        if (!local && file != ignore &&
            (!file.EndsWith("/" + ignore, StringComparison.Ordinal) || !path.StartsWith(file[..^ignore.Length], StringComparison.Ordinal)))
            throw Invalid();
        CheckIndexParents(root, relative);
        var full = Path.Combine(root, relative);
        if (new FileInfo(full).LinkTarget != null || Directory.Exists(full) || !Directory.Exists(Path.GetDirectoryName(full)))
            throw Invalid();
        var exists = File.Exists(full);
        var bytes = exists ? await WorktreeFile.ReadAsync(root, relative, 8 * 1024 * 1024, ct) : [];
        var mode = exists && !OperatingSystem.IsWindows() ? File.GetUnixFileMode(full) : default;
        proof += Hash($"{exists} {mode} {Convert.ToHexString(SHA256.HashData(bytes))}");
        var separator = bytes.Length > 0 && bytes[^1] != '\n' ? "\n" : "";
        var addition = Git.Encoding.GetBytes(separator + q.Message + "\n");

        async Task AppendRuleAsync(CancellationToken token)
        {
            _git.Identity.Verify();
            CheckIndexParents(root, relative);
            // Replace the entry atomically. Appending through a hard link could
            // otherwise write to a file outside the repository.
            using var directory = WorktreeFile.OpenDirectory(root, Path.GetDirectoryName(relative));
            var destination = PinnedName(directory, relative);
            var temporary = destination + "." + Guid.NewGuid().ToString("N");
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                try
                {
                    if (exists && !OperatingSystem.IsWindows())
                        File.SetUnixFileMode(temporary, mode);
                    await stream.WriteAsync(bytes, token);
                    await stream.WriteAsync(addition, token);
                    await stream.FlushAsync(token);
                    File.Move(temporary, destination, exists);
                }
                finally
                {
                    File.Delete(temporary);
                }
            }
        }

        return (proof, new(null, Execute: AppendRuleAsync),
            $"[{info.Branch}] Append an ignore rule · {DisplayIndexPath(file)}\n{q.Message}");
    }

    private async Task<(string, Command, string)> PrepareLinesAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        var path = ValidatePath(q.Path);
        var unstage = q.Action == "index-unstage-lines";
        var discard = q.Action == "index-discard-lines";
        if (q.Paths != null || q.Staged != unstage || q.Expected == null || q.Selection is not { } selection ||
            selection.First < 0 || selection.Last < selection.First || selection.Side is not ("both" or "old" or "new"))
            throw Invalid();
        var change = CurrentChange(info.Changes, path, unstage);
        CheckIndexScope(path, info.Changes);
        if (info.Submodules.Exists(x => x.Path == path) || (unstage ? change.Index : change.Worktree) is not ("M" or "A" or "D" or "R" or "?") ||
            new FileInfo(Path.Combine(_git.Root, path)).LinkTarget != null)
            throw Invalid();

        var diff = await DiffAsync(q, ct);
        if (q.Expected != diff.Fingerprint)
            throw Stale();
        var patch = SelectedPatch(path, diff.Text, selection, unstage || discard);
        string[] args = discard ? ["apply", "--whitespace=nowarn"] : ["apply", "--cached", "--whitespace=nowarn"];
        await _git.RunAsync([..args, "--check"], ct, patch);
        // Check the path Git itself decoded from the synthetic header.
        var stat = await _git.RunAsync(["apply", "--numstat", "-z"], ct, patch);
        if (stat.Split('\t', 3) is not [var added, var deleted, var destination] || destination != path + "\0")
            throw Invalid();
        proof += diff.Fingerprint + Hash(patch);
        if (discard)
            proof += await WorktreeProofAsync(path, ct);
        var summary = $"[{info.Branch}] {q.Action} · {DisplayIndexPath(path)}\n+{added} −{deleted}";
        var review = new StringBuilder(summary);
        foreach (var line in patch.AsSpan(patch.IndexOf("\n@@ ", StringComparison.Ordinal)).EnumerateLines())
        {
            if (line.IsEmpty || line[0] is not ('+' or '-' or '@'))
                continue;
            if (review.Length + line.Length > 8192)
            {
                review.Append("\n…");
                break;
            }
            review.Append('\n').Append(line);
        }
        return (proof, new(args, patch), review.ToString());
    }

    // Rebuild a patch solely from the server's fresh diff. In the direction of
    // application, unselected deletions remain context and unselected insertions
    // disappear. Keep entire context lines, CRLF bytes and EOF annotations.
    private static string SelectedPatch(string path, string diff, LineSelection selection, bool reverse)
    {
        var start = diff.IndexOf("\n@@ ", StringComparison.Ordinal);
        if (start < 0 || diff.Contains("\ndiff --git ", StringComparison.Ordinal) || diff.Contains('\0'))
            throw Invalid();
        string createMode = null, deleteMode = null;
        foreach (var header in diff[..start].Split('\n'))
        {
            if (header.StartsWith("new file mode ", StringComparison.Ordinal))
                createMode = header[14..];
            if (header.StartsWith("deleted file mode ", StringComparison.Ordinal))
                deleteMode = header[18..];
            if (header.StartsWith("index ", StringComparison.Ordinal) && header.EndsWith(" 120000", StringComparison.Ordinal))
                throw Invalid();
        }
        if (createMode is not (null or "100644" or "100755") || deleteMode is not (null or "100644" or "100755"))
            throw Invalid();
        if (reverse)
            (createMode, deleteMode) = (deleteMode, createMode);

        var output = new StringBuilder();
        var body = new StringBuilder();
        var row = 0;
        var delta = 0;
        var complete = true;
        var source = 0;
        var target = 0;
        var sourceStart = 0;
        var changed = false;
        var endOfFile = false;
        void FinishHunk()
        {
            if (changed)
            {
                var from = sourceStart - (source == 0 ? 1 : 0);
                var to = sourceStart + delta - (target == 0 ? 1 : 0);
                output.Append($"@@ -{from},{source} +{to},{target} @@\n").Append(body);
                delta += target - source;
            }
            body.Clear();
            changed = endOfFile = false;
            source = target = 0;
        }

        var remaining = diff.AsSpan(start + 1);
        while (!remaining.IsEmpty)
        {
            var newline = remaining.IndexOf('\n');
            if (newline <= 0)
                throw Invalid();
            var line = remaining[..newline];
            remaining = remaining[(newline + 1)..];
            if (line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                FinishHunk();
                var ranges = line.ToString().Split(' ', 4);
                if (ranges.Length != 4)
                    throw Invalid();
                var range = ranges[reverse ? 2 : 1][1..].Split(',');
                if (!int.TryParse(range[0], out sourceStart))
                    throw Invalid();
                if (range is [_, "0"])
                    sourceStart++;
                row++;
                continue;
            }

            const string marker = "\\ No newline at end of file\n";
            bool noNewline = remaining.StartsWith(marker, StringComparison.Ordinal);
            if (noNewline)
                remaining = remaining[marker.Length..];
            var sign = line[0];
            if (sign is not (' ' or '+' or '-'))
                throw Invalid();
            var select = sign != ' ' && row >= selection.First && row <= selection.Last &&
                (selection.Side == "both" || sign == (selection.Side == "old" ? '-' : '+'));
            row++;
            if (reverse && sign != ' ')
                sign = sign == '+' ? '-' : '+';
            if (!select && sign != ' ')
            {
                complete = false;
                if (sign == '+')
                    continue;
                sign = ' ';
            }
            changed |= select;
            if (sign != '+')
                source++;
            if (sign != '-')
            {
                if (endOfFile)
                    throw new RepositoryException("Select both sides of the final line to preserve its newline.");
                endOfFile = noNewline;
                target++;
            }
            body.Append(sign).Append(line[1..]).Append('\n');
            if (noNewline)
                body.Append(marker);
        }
        FinishHunk();
        if (selection.Last >= row || output.Length == 0)
            throw Invalid();

        // Never propagate rename or mode metadata when selecting text. A
        // partial removal of a deleted file keeps its unselected lines alive.
        var quoted = path.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
        var oldName = $"\"a/{quoted}\"";
        var newName = $"\"b/{quoted}\"";
        var result = new StringBuilder($"diff --git {oldName} {newName}\n");
        if (createMode != null)
        {
            result.Append($"new file mode {createMode}\n");
            oldName = "/dev/null";
        }
        else if (deleteMode != null && complete)
        {
            result.Append($"deleted file mode {deleteMode}\n");
            newName = "/dev/null";
        }
        return result.Append($"--- {oldName}\n+++ {newName}\n").Append(output).ToString();
    }
}
