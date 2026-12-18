using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    private async Task<Reply> RebaseListAsync(string onto, CancellationToken ct)
    {
        var log = await Run(["log", "--topo-order", "--cherry-pick", "--right-only", "--no-merges",
            "--no-show-signature", "--decorate=full", "-z", "-513",
            "--format=%H%x00%P%x00%s%x00%an%x00%as%x00%D%x00%ae%x00%at%x00%cn%x00%ce%x00%ct%x00%B",
            onto + "...HEAD", "--"], ct);
        var fields = log.Split('\0');
        List<Revision> commits = [];
        List<string> messages = [];
        for (int i = 0; i + 11 < fields.Length; i += 12)
        {
            commits.Add(new(fields[i], fields[i + 1], fields[i + 2], fields[i + 3], fields[i + 4], fields[i + 5],
                fields[i + 6], ulong.Parse(fields[i + 7]), fields[i + 8], fields[i + 9], ulong.Parse(fields[i + 10])));
            messages.Add(fields[i + 11]);
        }
        if (commits.Count > 512)
            throw new RepositoryException("Select a shorter range for interactive rebase (512 commits maximum).");
        return new() { Commits = commits, Messages = [..messages] };
    }

    private async Task<(string, Command, string)> PrepareRebaseAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        if (q.Steps is not { Length: > 0 and <= 512 } || q.Left != info.Head)
            throw Stale();
        var onto = Oid(q.Right);
        var range = await RebaseListAsync(onto, ct);
        var expected = range.Commits.Select(c => c.Oid).ToHashSet(StringComparer.Ordinal);
        var hasParent = false;
        List<string> summary = [];
        foreach (var step in q.Steps)
        {
            if (step == null || !expected.Remove(step.Oid) || step.Action is not ("pick" or "drop" or "edit" or "reword" or "squash" or "fixup")
                || (step.Action is "squash" or "fixup" && !hasParent) || step.Message == null || step.Message.Length > 65536
                || step.Message.Contains('\0') || (step.Action is "reword" or "squash" && string.IsNullOrWhiteSpace(step.Message)))
                throw Invalid();
            hasParent |= step.Action != "drop";
            summary.Add($"{step.Action} {step.Oid[..10]} {step.Message.Split('\n')[0]}");
        }
        if (expected.Count != 0)
            throw Stale();
        List<string> args = ["rebase", "--interactive", "--no-rebase-merges"];
        if (q.Ref?.AutoStash == true)
            args.Add("--autostash");
        if (q.NoVerify)
            args.Add("--no-verify");
        args.Add(onto);
        return (proof, new(null, Execute: token => RunRebaseAsync([..args], q.Steps, token)),
            $"git {string.Join(' ', args)}\n" + string.Join('\n', summary));
    }

    private static bool OwnsRebaseData(string folder)
    {
        var marker = new FileInfo(Path.Combine(folder, ".sourcegit"));
        return new DirectoryInfo(folder).LinkTarget == null && marker.Exists && marker.LinkTarget == null &&
            marker.Length == 0;
    }

    private static void RemoveRebaseData(string folder)
    {
        if (!OwnsRebaseData(folder))
            return;
        // Leave unrelated files alone, even after an interrupted operation.
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(file);
            if (name is "todo" or "head" || (name.Length is 40 or 64 && name.All(Uri.IsHexDigit)))
                File.Delete(file);
        }
        File.Delete(Path.Combine(folder, ".sourcegit"));
        if (!Directory.EnumerateFileSystemEntries(folder).Any())
            Directory.Delete(folder);
    }

    // Git invokes these two fixed editors via its shell. No editor code,
    // filenames or executable commands come from the wire. Messages are data
    // files keyed by verified object IDs. Keep them across a conflict/reconnect.
    private async Task RunRebaseAsync(string[] args, RebaseStep[] steps, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux())
            throw Invalid();
        var folder = Path.Combine(_gitDir, "sourcegit-rebase");
        if (new DirectoryInfo(folder).LinkTarget != null)
            throw Invalid();
        if (steps != null)
        {
            if (Directory.Exists(folder))
            {
                RemoveRebaseData(folder);
                if (Directory.Exists(folder))
                    throw new RepositoryException("The sourcegit-rebase directory already contains unrelated files.");
            }
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using (File.Open(Path.Combine(folder, ".sourcegit"), FileMode.CreateNew, FileAccess.Write)) { }
            await File.WriteAllLinesAsync(Path.Combine(folder, "todo"), steps.Select(s => $"{s.Action} {s.Oid}"), ct);
            foreach (var step in steps)
                await File.WriteAllTextAsync(Path.Combine(folder, step.Oid), step.Message, ct);
            await File.WriteAllTextAsync(Path.Combine(folder, "head"), (await Run(["rev-parse", "HEAD"], ct)).Trim(), ct);
        }

        try
        {
            Dictionary<string, string> env = null;
            var original = Path.Combine(_gitDir, "rebase-merge", "orig-head");
            if (steps != null || (OwnsRebaseData(folder) && File.Exists(original) && File.Exists(Path.Combine(folder, "head")) &&
                File.ReadAllText(original).Trim() == File.ReadAllText(Path.Combine(folder, "head"))))
            {
                env = new()
                {
                    ["SOURCEGIT_REBASE"] = folder,
                    ["SOURCEGIT_DONE"] = Path.Combine(_gitDir, "rebase-merge", "done"),
                    ["GIT_SEQUENCE_EDITOR"] = "sh -c 'cat \"$SOURCEGIT_REBASE/todo\" > \"$1\"' sourcegit",
                    ["GIT_EDITOR"] = "sh -c 'line=$(tail -n 1 \"$SOURCEGIT_DONE\") || exit 1; " +
                        "case \"$line\" in reword\\ *|squash\\ *|fixup\\ *) ;; *) exit 0 ;; esac; " +
                        "id=${line#* }; id=${id%% *}; case \"$id\" in *[!a-f0-9]*|\"\") exit 1 ;; esac; " +
                        "cat \"$SOURCEGIT_REBASE/$id\" > \"$1\"' sourcegit"
                };
            }
            await _git.RunAsync(args, ct, write: true, environment: env);
        }
        finally
        {
            if (InProgress() != "rebase" && Directory.Exists(folder))
                RemoveRebaseData(folder);
        }
    }
}
