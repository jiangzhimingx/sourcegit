using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    private sealed record Command(string[] Args, string Input = null, string[] FollowUp = null);
    private sealed record Plan(Query Request, string Ticket, string Snapshot, Command Command, DateTime Expires);
    private Plan _pending;

    private static RepositoryException Stale() => new("Repository changed. Refresh and review the changes again.", -32010);
    private static RepositoryException Invalid() => new("Invalid action, target or repository state.", -32602);

    private string Journal(string id)
    {
        if (!Guid.TryParseExact(id, "D", out var operation))
            throw Invalid();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!Path.IsPathFullyQualified(home))
            throw new RepositoryException("Missing home directory for operation status.");
        var folder = Path.Combine(home, ".sourcegit-server", "operations", Hash(_common));
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, operation.ToString("N"));
    }

    private static void Record(string path, string state)
    {
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(Git.Encoding.GetBytes(state));
            file.Flush(true);
        }
        File.Move(temporary, path, true);
    }

    private Reply CheckOperation(Query q)
    {
        var file = Journal(q.OperationId);
        var state = File.Exists(file) ? File.ReadAllText(file) : "unknown";
        return new() { State = state, OperationId = q.OperationId };
    }

    private async Task<Reply> PlanAsync(Query q, CancellationToken ct)
    {
        _pending = null;
        if (File.Exists(Journal(q.OperationId)))
            throw new RepositoryException("This operation has already been submitted.", -32012);

        var (snapshot, command, description) = await PrepareAsync(q, ct);
        var ticket = Guid.NewGuid().ToString("N");
        _pending = new(q, ticket, snapshot, command, DateTime.UtcNow.AddMinutes(2));
        return new() { Ticket = ticket, OperationId = q.OperationId, Text = description };
    }

    private async Task<Reply> ApplyAsync(Query q, CancellationToken ct)
    {
        var plan = _pending;
        _pending = null;
        if (plan == null || plan.Ticket != q.Ticket || plan.Request.OperationId != q.OperationId || plan.Expires < DateTime.UtcNow)
            throw Stale();

        string file = Journal(q.OperationId);
        FileStream gate;
        try
        {
            gate = File.Open(Path.Combine(Path.GetDirectoryName(file), "repository.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }
        catch (IOException)
        {
            throw new RepositoryException("Another SourceGit session is writing to this repository.", -32013);
        }
        using (gate)
        {
            if (File.Exists(file))
                throw new RepositoryException("Already submitted. Check operation status.", -32012);
            var (snapshot, _, _) = await PrepareAsync(plan.Request, ct);
            if (plan.Snapshot != snapshot)
                throw Stale();

            // Never replay a write after lost output. A running record without a final state needs reconciliation.
            Record(file, "running");
            try
            {
                await _git.RunAsync(plan.Command.Args, ct, plan.Command.Input, write: true);
                if (plan.Command.FollowUp != null)
                    await _git.RunAsync(plan.Command.FollowUp, ct, write: true);
            }
            catch (RepositoryException)
            {
                Record(file, "failed");
                throw;
            }
            Record(file, "succeeded");
            Schedule();
            return new() { OperationId = q.OperationId, State = "succeeded" };
        }
    }

    private async Task<(string Snapshot, Command Command, string Description)> PrepareAsync(Query q, CancellationToken ct)
    {
        var info = await RefreshAsync(ct);
        var state = info.State;
        var action = q.Action;
        var target = q.Target;
        if (q.Message?.Length > 65536 || q.Message?.Contains('\0') == true ||
            target?.Length > 256 || target?.StartsWith('-') == true || target?.Any(char.IsControl) == true)
            throw Invalid();
        if (state != "ready" && action is not ("stage" or "unstage" or "continue" or "abort" or "skip" or "commit"))
            throw Invalid();

        var proof = info.Fingerprint + state + Hash(await Run(["ls-files", "--stage", "-z"], ct));
        var description = $"{info.Branch} · {action}";
        Command command;
        if (action is "stage" or "unstage")
        {
            var unstage = action == "unstage";
            var selection = q.Paths ?? [ValidatePath(q.Path)];
            if (selection.Length is 0 or > 512 || selection.Distinct().Count() != selection.Length ||
                (q.Paths != null && (q.Hunk != null || q.Path != null || q.Expected != null)))
                throw Invalid();

            var paths = new List<string>();
            var fingerprints = new List<string>();
            Command partial = null;
            foreach (var path in selection)
            {
                ValidatePath(path);
                var change = info.Changes.Find(x => x.Path == path);
                if (change == null || !(unstage ? change.IsStaged : change.IsUnstaged))
                    throw Stale();
                if (change.IsUnmerged && (unstage || q.Hunk != null))
                    throw Invalid();
                var module = info.Submodules.Find(x => x.Path == path);
                if (module == null)
                    CheckScope(change.Path, info.Changes);
                else
                {
                    // Only a tracked gitlink can be staged as a directory. Never
                    // descend into an unregistered nested repo or stage its files.
                    if (q.Hunk != null || (!unstage && module.Status == "uninitialized"))
                        throw Invalid();
                    fingerprints.Add(module.Oid);
                }
                if (change.OriginalPath != null)
                    CheckScope(change.OriginalPath, info.Changes);

                if (q.Hunk != null && q.IgnoreWhitespace)
                    throw Invalid();
                var diff = await DiffAsync(new()
                {
                    Path = path, Staged = unstage, ContextLines = q.ContextLines, IgnoreWhitespace = q.IgnoreWhitespace
                }, ct);
                if (q.Expected != null && q.Expected != diff.Fingerprint)
                    throw Stale();
                fingerprints.Add(diff.Fingerprint);
                if (q.IgnoreWhitespace)
                    fingerprints.Add((await DiffAsync(new() { Path = path, Staged = unstage }, ct)).Fingerprint);
                description += "\n" + change.Label;
                if (change.IsUnmerged)
                {
                    description += "\nMark this conflict as resolved using the working tree.";
                    fingerprints.Add(Hash(await Run(["diff", "--ours", "--full-index", "--no-ext-diff", "--no-textconv", "--", path], ct)));
                }
                if (q.Hunk is int hunk)
                {
                    if ((unstage ? change.Index : change.Worktree) != "M" || change.OriginalPath != null)
                        throw Invalid();
                    var patch = SelectHunk(diff.Text, hunk);
                    string[] args = unstage ? ["apply", "--cached", "--reverse"] : ["apply", "--cached"];
                    await _git.RunAsync([..args, "--check"], ct, patch);
                    partial = new(args, patch);
                    description += $"\n@@ {hunk + 1}";
                }
                paths.Add(path);
                if (change.OriginalPath != null && (unstage ? change.Index : change.Worktree) == "R")
                    paths.Add(change.OriginalPath);
            }
            proof += string.Concat(fingerprints);
            string[] commandArgs = !unstage ? ["add", "-A"] :
                info.Head == "(initial)" ? ["rm", "--cached"] : ["restore", "--staged"];
            command = partial ?? new([..commandArgs, "--", ..paths]);
        }
        else
        {
            if (q.Expected != null && q.Expected != info.Fingerprint)
                throw Stale();
            proof += Hash(await Run(["for-each-ref", "--format=%(refname) %(objectname)"], ct));
            if (action?.StartsWith("worktree-", StringComparison.Ordinal) == true ||
                action?.StartsWith("submodule-", StringComparison.Ordinal) == true)
                return await PrepareLayoutAsync(q, info, proof, ct);

            if (action == "restore-revision")
            {
                var path = ValidatePath(q.Path);
                var revision = Oid(q.Right);
                var entry = (await TreeAsync(q with { Action = "entry" }, ct)).Entries.SingleOrDefault();
                if (entry == null || entry.Path != path || entry.Type is not ("blob" or "commit"))
                    throw Invalid();
                if (entry.Type != "commit" || !info.Submodules.Any(x => x.Path == path))
                    CheckScope(path, info.Changes);
                if (info.Changes.Any(x => x.Path == path && x.Worktree == "?"))
                    throw Invalid();
                proof += Hash(await Run(["diff", "--binary", "--no-ext-diff", "--no-textconv", "--", path], ct));
                command = new(["checkout", "--no-recurse-submodules", "--no-overlay", revision, "--", path]);
                description += $"\n{revision}\n{path}\nReplace this file in the working tree and index.";
            }
            else if (action is "commit" or "amend")
            {
                if (string.IsNullOrWhiteSpace(q.Message))
                    throw new RepositoryException("Enter a commit message.");
                description += "\n" + q.Message + "\n\n" + string.Join('\n', info.Changes.Where(x => x.IsStaged).Select(x => x.Label));
                command = new(action == "commit" ? ["commit", "-F", "-"] : ["commit", "--amend", "-F", "-"], q.Message);
            }
            else
            {
                proof += Hash(await Run(["diff", "--binary", "--no-ext-diff", "--no-textconv"], ct));
                var args = ActionArguments(action, target, info);
                description = $"[{info.Branch}] git {string.Join(' ', args)}";
                if (action is "stash-apply" or "stash-pop")
                {
                    var stash = info.StashEntries.First(x => x.Name == target);
                    description += $"\n{stash.Name} {stash.Oid} {stash.Message}";
                }
                if (action is "fetch" or "pull" or "push")
                {
                    string[] remoteArgs = action == "push" ? ["remote", "get-url", "--push", "--all", target] :
                        ["remote", "get-url", "--all", target];
                    var destinations = await Run(remoteArgs, ct);
                    proof += Hash(destinations);
                    foreach (var url in destinations.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        description += "\n" + Git.Redact(url.Split('?', '#')[0]);
                }
                command = new(args);
            }
        }
        return (proof, command, description);
    }

    // Even with --literal-pathspecs, Git recursively matches a directory and may
    // remove a tracked ancestor when adding a child. Never widen a one-file ticket.
    private void CheckScope(string path, List<Change> changes)
    {
        bool Overlaps(string other) => other != null &&
            (other.StartsWith(path + "/", StringComparison.Ordinal) || path.StartsWith(other + "/", StringComparison.Ordinal));
        if (Directory.Exists(Path.Combine(_git.Root, path)) ||
            changes.Any(x => Overlaps(x.Path) || Overlaps(x.OriginalPath)))
            throw new RepositoryException("File/directory conflict or nested repository. Resolve it on the server.");
    }

    private string[] ActionArguments(string action, string target, Reply info)
    {
        switch (action)
        {
            case "switch" when info.References.Any(x => x.Name == $"refs/heads/{target}"):
                return ["switch", "--no-guess", target];
            case "branch" or "tag" when !string.IsNullOrWhiteSpace(target):
                return [action, "--", target];
            case "merge" or "rebase" when info.References.Any(x => x.Name == target):
                return action == "merge" ? ["merge", "--no-edit", target] : ["rebase", target];
            case "cherry-pick" or "revert":
                return [action, "--no-edit", Oid(target)];
            case "stash":
                return ["stash", "push"];
            case "stash-pop" or "stash-apply" when info.StashEntries.Any(x => x.Name == target):
                return ["stash", action[6..], target];
            case "fetch" or "pull" or "push" when _network && info.Remotes.Contains(target) && !target.Contains('/'):
                if (action == "fetch")
                    return ["fetch", "--no-recurse-submodules", target];
                if (!info.References.Any(x => x.Name == $"refs/heads/{info.Branch}"))
                    throw Invalid();
                return action == "pull" ? ["pull", "--ff-only", "--no-recurse-submodules", target, $"refs/heads/{info.Branch}"] :
                    ["push", "--no-recurse-submodules", target, $"HEAD:refs/heads/{info.Branch}"];
            case "continue" or "abort" or "skip" when info.State is "rebase" or "merge" or "revert" or "cherry-pick" or "am":
                if (action == "skip" && info.State == "merge")
                    throw Invalid();
                return [info.State, "--" + action];
            default:
                throw Invalid();
        }
    }

    private static string SelectHunk(string diff, int index)
    {
        var parts = diff.Split("\n@@ ", StringSplitOptions.None);
        if (index < 0 || index >= parts.Length - 1 || parts[0].Contains("\nold mode ", StringComparison.Ordinal) ||
            diff.Contains("\ndiff --git ", StringComparison.Ordinal))
            throw Invalid();
        return parts[0] + "\n@@ " + parts[index + 1] + (index < parts.Length - 2 ? "\n" : "");
    }
}
