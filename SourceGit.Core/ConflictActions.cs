using System.Security.Cryptography;
using System.Text;
using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    private sealed record ConflictSnapshot(string Path, string[] Stages, string State, string Fingerprint,
        int MarkerSize, string Text = null, string Mode = null, bool Bom = false);

    private async Task<Reply> ReadConflictAsync(string method, Query q, CancellationToken ct)
    {
        if (method != "conflict.open" || q.Paths != null)
            throw Invalid();

        var info = await RefreshAsync(ct);
        var file = await InspectConflictAsync(ValidatePath(q.Path), info, ct);
        return new()
        {
            Conflict = new(await ConflictSideAsync(info.Head, ct), info.Progress?.Source, file.MarkerSize),
            State = file.State,
            Text = file.Text,
            Fingerprint = file.Fingerprint,
        };
    }

    private async Task<ConflictSnapshot> InspectConflictAsync(string path, Reply info, CancellationToken ct)
    {
        var change = info.Changes.Find(x => x.Path == path && x.IsUnmerged) ?? throw Stale();
        var raw = await Run(["ls-files", "--unmerged", "-z", "--", path], ct);
        if (raw.Length == 0)
            throw Stale();

        // Git's unmerged index is authoritative even for a deleted side, a symlink
        // or a gitlink. Keep the exact mode and object ID to promote to stage zero.
        var stages = new string[4];
        foreach (var entry in raw.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 2 || entry[(tab + 1)..] != path || entry[tab - 1] is < '1' or > '3')
                throw Invalid();
            stages[entry[tab - 1] - '0'] = entry[..(tab - 2)];
        }

        var markerSize = 7;
        var prefix = $"{_id}\0{info.State}\0{info.Progress?.Source?.Oid}\0{info.Head}\0{path}\0{raw}";
        ConflictSnapshot Result(string state, string digest, string text = null, string mode = null, bool bom = false)
            => new(path, stages, state, Hash($"{prefix}{state}\0{markerSize}\0{mode}\0{digest}"), markerSize, text, mode, bom);

        var fullPath = Path.Combine(_git.Root, path);
        if (stages.Any(x => x?.StartsWith("160000 ", StringComparison.Ordinal) == true))
        {
            if (stages.Any(x => x != null && !x.StartsWith("160000 ", StringComparison.Ordinal)))
                throw Invalid();
            string head = null;
            if (info.Submodules.Any(x => x.Path == path) && Path.Exists(Path.Combine(fullPath, ".git")))
                head = (await new Git(fullPath).RunAsync(["rev-parse", "--verify", "HEAD"], ct)).Trim();
            return Result("submodule", head, mode: head == null ? null : "160000");
        }

        CheckScope(path, info.Changes);
        var file = new FileInfo(fullPath);
        if (file.LinkTarget != null)
            return Result("symlink", file.LinkTarget);
        if (!file.Exists)
            return Result("missing", "");

        string mode = !OperatingSystem.IsWindows() && file.UnixFileMode.HasFlag(UnixFileMode.UserExecute) ? "100755" : "100644";
        byte[] data;
        try
        {
            data = await WorktreeFile.ReadAsync(_git.Root, path, MediaLimits.Preview, ct);
        }
        catch (RepositoryException e) when (e.Code == -32030)
        {
            return Result("large", await WorktreeFile.HashAsync(_git.Root, path, ct), mode: mode);
        }

        var hash = Convert.ToHexString(SHA256.HashData(data));
        if (data.AsSpan().Contains((byte)0))
            return Result("binary", hash, mode: mode);
        string text;
        try { text = Git.Encoding.GetString(data); }
        catch (DecoderFallbackException) { return Result("binary", hash, mode: mode); }

        var attributes = (await Run(["check-attr", "-z", "conflict-marker-size", "merge", "--", path], ct)).Split('\0');
        if (int.TryParse(attributes[2], out int size) && size > 0)
            markerSize = size;
        if (attributes[5] is "unset" or "binary")
            return Result("binary", hash, mode: mode);
        if (change.Index + change.Worktree is not ("UU" or "AA"))
            return Result("deleted", hash, mode: mode);

        var bom = text.StartsWith('\uFEFF');
        if (bom)
            text = text[1..];
        var blocks = ConflictBlock.Parse(text.Split('\n'), markerSize);
        if (blocks == null)
            return Result("malformed", hash, mode: mode);
        return blocks.Count == 0 ? Result("resolved", hash, mode: mode) : Result("text", hash, text, mode, bom);
    }

    private static void CheckConflictStage(ConflictSnapshot file)
    {
        if (file.State is "text" or "malformed")
            throw new RepositoryException("Resolve the conflict markers before staging this file.");
        if (file.State == "submodule" && file.Mode == null)
            throw new RepositoryException("Select a side or initialize the submodule before staging it.");
    }

    private async Task<string> ConflictFingerprintAsync(string path, Reply info, CancellationToken ct)
    {
        var file = await InspectConflictAsync(path, info, ct);
        CheckConflictStage(file);
        return file.Fingerprint;
    }

    private async Task<(string, Command, string)> PrepareConflictAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        var save = q.Action == "conflict-save";
        var stage = q.Action == "conflict-stage";
        if (q.Action is not ("conflict-ours" or "conflict-theirs" or "conflict-save" or "conflict-stage") ||
            q.Hunk != null || q.Staged || q.Paths != null && (q.Path != null || save || stage || q.Expected != null) ||
            save != (q.Resolutions != null))
            throw Invalid();

        var paths = q.Paths ?? [ValidatePath(q.Path)];
        if (paths.Length is 0 or > 512 || paths.Distinct().Count() != paths.Length)
            throw Invalid();

        int side = q.Action == "conflict-ours" ? 2 : 3;
        var description = new StringBuilder($"{info.Branch} · {q.Action}");
        var entries = new StringBuilder();
        var checkout = new List<string>();
        var fingerprints = new StringBuilder(proof);
        foreach (var path in paths)
        {
            var file = await InspectConflictAsync(ValidatePath(path), info, ct);
            if (q.Paths == null && file.Fingerprint != q.Expected)
                throw Stale();
            fingerprints.Append(file.Fingerprint);
            description.Append('\n').Append(info.Changes.Find(x => x.Path == path).Label);

            if (stage)
            {
                CheckConflictStage(file);
                description.Append("\nStage the current working tree version.");
                return (fingerprints.ToString(), new(["add", "-A", "--", path]), description.ToString());
            }
            if (save)
            {
                if (file.State != "text")
                    throw Invalid();
                var merged = ResolveConflict(file, q.Resolutions);
                description.Append($"\nSave and stage {q.Resolutions.Length} resolved conflict(s).");
                return (fingerprints.ToString(), new(null, Execute: token => SaveConflictAsync(file, merged, token)), description.ToString());
            }

            var selected = file.Stages[side];
            if (file.State != "submodule")
                checkout.Add(path);
            else
                description.Append(" · update gitlink only");
            description.Append(selected == null ? " · delete" : $" · {selected}");
            // First remove all old stages, then insert the chosen object (if any).
            entries.Append("0 ").Append('0', file.Stages.First(x => x != null).Length - 7).Append('\t').Append(path).Append('\0');
            if (selected != null)
                entries.Append(selected).Append('\t').Append(path).Append('\0');
        }

        async Task ResolveAsync(CancellationToken token)
        {
            if (checkout.Count > 0)
            {
                // --no-overlay removes the file when the chosen stage was deleted.
                await _git.RunAsync(["checkout", "--no-recurse-submodules", "--no-overlay",
                    side == 2 ? "--ours" : "--theirs", "--", ..checkout], token, write: true);
            }
            await _git.RunAsync(["update-index", "-z", "--index-info"], token, entries.ToString(), write: true);
        }
        return (fingerprints.ToString(), new(null, Execute: ResolveAsync), description.ToString());
    }

    private static string ResolveConflict(ConflictSnapshot file, string[] resolutions)
    {
        // Do not accept an arbitrary replacement file. Replay only the choices
        // for the exact marker ranges and unchanged lines that the user saw.
        var lines = file.Text.Split('\n');
        var blocks = ConflictBlock.Parse(lines, file.MarkerSize);
        if (blocks == null || blocks.Count == 0 || resolutions.Length != blocks.Count)
            throw Invalid();

        var result = new List<string>();
        var next = 0;
        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            result.AddRange(lines[next..block.Start]);
            var ours = lines[(block.Start + 1)..block.Base];
            var theirs = lines[(block.Separator + 1)..block.End];
            var choice = resolutions[i];
            if (choice is not ("ours" or "theirs" or "ours-first" or "theirs-first"))
                throw Invalid();
            if (choice == "theirs-first")
                result.AddRange(theirs);
            if (choice != "theirs")
                result.AddRange(ours);
            if (choice is "theirs" or "ours-first")
                result.AddRange(theirs);
            next = block.End + 1;
        }
        result.AddRange(lines[next..]);
        return (file.Bom ? "\uFEFF" : "") + string.Join('\n', result);
    }

    private async Task SaveConflictAsync(ConflictSnapshot file, string merged, CancellationToken ct)
    {
        // Let Git run the same clean/checkout conversions it would use for an
        // ordinary edit. Neither endpoint writes through the worktree file.
        var oid = Oid((await _git.RunAsync(["hash-object", "-w", "--path=" + file.Path, "--stdin"], ct, merged, write: true)).Trim());
        await _git.RunAsync(["update-index", "--add", "--cacheinfo", file.Mode, oid, file.Path], ct, write: true);
        await _git.RunAsync(["checkout-index", "--force", "--", file.Path], ct, write: true);
    }

    private async Task<ConflictSide> ConflictSideAsync(string reference, CancellationToken ct)
    {
        if (reference is null or "(initial)")
            return null;
        try
        {
            var result = await Run(["show", "-s", "--no-show-signature", "--decorate=full",
                "--format=%H%x00%s%x00%D%x00%an%x00%ae%x00%at", reference, "--"], ct);
            var fields = result.TrimEnd('\n').Split('\0');
            if (fields.Length != 6 || !ulong.TryParse(fields[5], out var time))
                return null;
            return new(Oid(fields[0]), fields[1], fields[2], fields[3], fields[4], time);
        }
        catch (RepositoryException e) when (e.Code == -32020)
        {
            // Some older rebase backends do not expose REBASE_HEAD.
            return null;
        }
    }

    private async Task<ProgressInfo> ReadProgressAsync(CancellationToken ct)
    {
        var state = InProgress();
        if (state is "ready" or "bisect")
            return null;

        var proof = new StringBuilder(_id + state);
        async Task<string> ReadAsync(string name)
        {
            if (!File.Exists(Path.Combine(_gitDir, name)))
                return null;
            var bytes = await WorktreeFile.ReadAsync(_gitDir, name, MediaLimits.Preview, ct);
            proof.Append(name).Append(Convert.ToHexString(SHA256.HashData(bytes)));
            return Encoding.UTF8.GetString(bytes).TrimEnd();
        }

        var reference = state switch
        {
            "merge" => "MERGE_HEAD",
            "cherry-pick" => "CHERRY_PICK_HEAD",
            "rebase" => "REBASE_HEAD",
            "revert" => "REVERT_HEAD",
            _ => null,
        };
        string id = reference == null ? null : await ReadAsync(reference);
        var message = await ReadAsync("MERGE_MSG");
        int step = 0, total = 0;
        if (state == "rebase")
        {
            id ??= await ReadAsync("rebase-merge/stopped-sha");
            message ??= await ReadAsync("rebase-merge/message");
            await ReadAsync("rebase-merge/git-rebase-todo");
            await ReadAsync("rebase-merge/onto");
        }
        if (state == "am" || state == "rebase" && Directory.Exists(Path.Combine(_gitDir, "rebase-apply")))
        {
            int.TryParse(await ReadAsync("rebase-apply/next"), out step);
            int.TryParse(await ReadAsync("rebase-apply/last"), out total);
            if (state == "rebase")
                id ??= await ReadAsync("rebase-apply/original-commit");
            message ??= await ReadAsync("rebase-apply/final-commit");
        }
        if (state is "cherry-pick" or "revert")
            await ReadAsync("sequencer/todo");

        var oid = id?.Split('\n')[0];
        var source = oid?.Length is 40 or 64 && oid.All(Uri.IsHexDigit) ? await ConflictSideAsync(oid, ct) : null;
        return new(source, message, step, total, Hash(proof.ToString()));
    }

    private async Task<(string, Command, string)> PrepareProgressAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        var progress = info.Progress;
        if (progress == null || q.Expected != null && q.Expected != progress.Fingerprint && q.Expected != info.Fingerprint)
            throw Stale();
        if (q.Action == "continue" && info.Changes.Any(x => x.IsUnmerged))
            throw new RepositoryException("Resolve all conflicts before continuing.");
        if (q.Message != null && (q.Action != "continue" || string.IsNullOrWhiteSpace(q.Message)))
            throw Invalid();

        var args = ActionArguments(q.Action, null, info);
        proof += progress.Fingerprint + Hash(await Run(["diff", "--binary", "--no-ext-diff", "--no-textconv"], ct));
        foreach (var conflict in info.Changes.Where(x => x.IsUnmerged))
            proof += (await InspectConflictAsync(conflict.Path, info, ct)).Fingerprint;

        var description = $"[{info.Branch}] git {string.Join(' ', args)}";
        if (progress.Source != null)
            description += $"\n{progress.Source.Oid[..10]} {progress.Source.Subject}";
        string messageFile = null;
        if (q.Message != null && q.Message != progress.Message)
        {
            messageFile = new[] { "MERGE_MSG", "rebase-merge/message", "rebase-apply/final-commit" }
                .FirstOrDefault(path => File.Exists(Path.Combine(_gitDir, path))) ?? throw Invalid();
            description += "\n" + q.Message;
            proof += messageFile;
        }

        async Task ExecuteAsync(CancellationToken token)
        {
            if (messageFile != null)
            {
                // Pin the administrative directory and replace only the existing
                // message. Never write through an alias or edit a user's gitfile.
                _git.Identity.Verify();
                using var dir = WorktreeFile.OpenDirectory(_gitDir, Path.GetDirectoryName(messageFile));
                var folder = $"/proc/self/fd/{dir.DangerousGetHandle()}";
                var temporary = Path.Combine(folder, "sourcegit-" + Guid.NewGuid().ToString("N"));
                try
                {
                    await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                        await output.WriteAsync(Git.Encoding.GetBytes(q.Message + "\n"), token);
                    File.Move(temporary, Path.Combine(folder, Path.GetFileName(messageFile)), true);
                }
                finally
                {
                    File.Delete(temporary);
                    GC.KeepAlive(dir);
                }
            }
            if (info.State == "rebase")
                await RunRebaseAsync(args, null, token);
            else
                await _git.RunAsync(args, token, write: true);
        }
        return (proof, new(null, Execute: ExecuteAsync), description);
    }
}
