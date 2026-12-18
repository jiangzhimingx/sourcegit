using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    private async Task<Reply> ReadRefAsync(string method, Query q, CancellationToken ct)
    {
        switch (method)
        {
            case "ref.description":
            case "ref.merge-mode":
            {
                // Tooltips should not refresh status and every branch's tracking history.
                var branch = BranchName(q.SourceRef);
                var tip = (await Run(["show-ref", "--verify", "--hash", "--", q.SourceRef], ct)).Trim();
                if (tip != Oid(q.Right))
                    throw Stale();
                var key = method == "ref.description" ? "description" : "mergeoptions";
                var value = await _git.RunAsync(["config", "--get", $"branch.{branch}.{key}"], ct, diffExit: true);
                return new() { Text = value.TrimEnd('\n') };
            }
            case "ref.merge-message":
            {
                _git.Identity.Verify();
                var file = q.Target switch
                {
                    "squash" => "SQUASH_MSG",
                    "merge" => "MERGE_MSG",
                    _ => throw Invalid(),
                };
                return new() { Text = File.Exists(Path.Combine(_gitDir, file)) ?
                    Git.Encoding.GetString(await WorktreeFile.ReadAsync(_gitDir, file, 1024 * 1024, ct)) : "" };
            }
            case "ref.tag-sign":
            {
                var value = await _git.RunAsync(["config", "--bool", "--get", "tag.gpgsign"], ct, diffExit: true);
                return new() { Text = value.Trim() };
            }
            case "ref.test-merge" or "ref.test-rebase" when _write:
                return await TestRevisionAsync(method == "ref.test-rebase", Oid(q.Left), Oid(q.Right), ct);
            case "ref.stash-patch":
            {
                var stash = FindStash(await RefreshAsync(ct), q);
                return new() { Text = await StashPatchAsync(stash, null, null, ct) };
            }
            default:
                throw Invalid();
        }
    }

    // Both probes create temporary objects. Redirect their writes away from
    // the checkout so that a preview does not add unreachable objects.
    private async Task<Reply> TestRevisionAsync(bool rebase, string head, string source, CancellationToken ct)
    {
        if (!await SupportsRefFeatureAsync(2, rebase ? 44 : 38, ct))
            return new() { State = "unsupported" };
        var temp = Directory.CreateTempSubdirectory("sourcegit-merge-");
        try
        {
            var objects = Path.Combine(_common, "objects").Replace("\\", "\\\\").Replace("\"", "\\\"");
            var environment = new Dictionary<string, string>
            {
                ["GIT_OBJECT_DIRECTORY"] = temp.FullName,
                ["GIT_ALTERNATE_OBJECT_DIRECTORIES"] = $"\"{objects}\"",
            };
            string[] args;
            if (rebase)
            {
                var common = Oid((await Run(["merge-base", head, source], ct)).Trim());
                if (common == head)
                    return new() { State = "clean" };
                args = ["replay", "--onto", source, $"{common}..{head}"];
            }
            else
                args = ["merge-tree", "--write-tree", head, source];
            await _git.RunAsync(args, ct, environment: environment);
            return new() { State = "clean" };
        }
        catch (RepositoryException e) when (e.Code == -32020)
        {
            return new() { State = e.Message == "Git failed (1)" ? "conflict" : "unknown" };
        }
        finally
        {
            temp.Delete(true);
        }
    }

    private static Reference FindRef(Reply info, string name, string expected = null)
    {
        if (string.IsNullOrEmpty(name))
            throw Invalid();
        var reference = info.References.Find(r => r.Name == name);
        if (reference == null || (expected != null && reference.Oid != Oid(expected)))
            throw Stale();
        return reference;
    }

    private static string BranchName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 4096 || name.Any(char.IsControl))
            throw Invalid();
        if (name.StartsWith("refs/heads/", StringComparison.Ordinal))
            return name[11..];
        if (name.StartsWith("refs/remotes/", StringComparison.Ordinal))
        {
            var split = name.IndexOf('/', 13);
            if (split > 13)
                return name[(split + 1)..];
        }
        throw Invalid();
    }

    private static string LocalBranch(Reference reference)
        => reference.Name.StartsWith("refs/heads/", StringComparison.Ordinal) ? reference.Name[11..] : throw Invalid();

    private async Task ValidateNewRefAsync(string name, bool tag, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 256 || name.Any(char.IsControl) ||
            name == "@" || !tag && name == "HEAD" || name.StartsWith('-'))
            throw Invalid();
        await Run(["check-ref-format", (tag ? "refs/tags/" : "refs/heads/") + name], ct);
    }

    private static string[] RefSelection(string[] selected)
    {
        if (selected is not { Length: > 0 and <= 512 } || selected.Any(string.IsNullOrEmpty) ||
            selected.Distinct().Count() != selected.Length)
            throw Invalid();
        return selected;
    }

    // Commands are prepared twice, once before confirmation and once while holding
    // the repository write lock. Never accept an option or a revision expression
    // from the client without mapping it to a supported choice or an exact ref.
    private async Task<(string, Command, string)> PrepareRefAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        if (q.Expected != null && q.Expected != info.Fingerprint)
            throw Stale();
        if (q.Paths != null && q.Action is not ("ref-stash" or "ref-stash-apply-files" or "ref-stash-checkout-files"))
            throw Invalid();
        var options = q.Ref ?? new();
        var commands = new List<Command>();
        var review = new List<string>();
        var touchesCheckout = false;
        var includeUntracked = false;
        var target = q.Target;
        if (q.Left != null && Oid(q.Left) != info.Head)
            throw Stale();

        string Source() => q.SourceRef == null ? Oid(q.Right) : FindRef(info, q.SourceRef, q.Right).Name;
        Reference Local()
        {
            var local = FindRef(info, q.SourceRef, q.Right);
            LocalBranch(local);
            return local;
        }

        // Moving a branch checked out elsewhere would leave its index and
        // worktree out of sync. Include changes to attachments in the ticket.
        proof += Hash(string.Join('\0', info.Worktrees.Select(w => $"{w.Path}\0{w.Branch}\0{w.Locked}")));
        proof += Hash(await Run(["config", "--local", "--null", "--list"], ct));

        switch (q.Action)
        {
            case "ref-create-branch":
            case "ref-checkout":
            case "ref-checkout-ff":
            case "ref-detach":
            {
                var create = q.Action == "ref-create-branch";
                var checkout = !create || options.Checkout;
                var args = new List<string>();
                if (checkout)
                {
                    touchesCheckout = true;
                    if (options.DiscardChanges && options.AutoStash)
                        throw Invalid();
                    args.AddRange(["switch", "--no-guess", "--no-recurse-submodules"]);
                    if (options.DiscardChanges)
                    {
                        args.Add("--discard-changes");
                        includeUntracked = true;
                        review.Add("Discard local changes. Untracked files in the way may also be removed.");
                    }

                    if (info.Branch == "(detached)" && info.Head != q.Right &&
                        (await Run(["for-each-ref", "--contains", info.Head, "--count=1", "--format=%(refname)"], ct)).Length == 0)
                        review.Add($"No branch or tag retains detached HEAD {info.Head}.");
                }
                else
                {
                    args.Add("branch");
                    if (q.Force)
                        args.Add("--force");
                }

                if (create)
                {
                    await ValidateNewRefAsync(target, false, ct);
                    var source = Source();
                    if (info.Worktrees.Any(w => w.Branch == "refs/heads/" + target &&
                        (!checkout || !q.Force || w.RelativePath != ".")))
                        throw Invalid();
                    if (q.Track && !source.StartsWith("refs/remotes/", StringComparison.Ordinal))
                        throw Invalid();
                    args.Add(q.Track ? "--track" : "--no-track");
                    if (checkout)
                        args.Add(q.Force ? "-C" : "-c");
                    args.AddRange([target, source]);
                }
                else if (q.Action == "ref-detach")
                {
                    args.AddRange(["--detach", Oid(q.Right)]);
                }
                else
                {
                    var branch = Local();
                    if (info.Worktrees.Any(w => w.Branch == branch.Name && w.RelativePath != "."))
                        throw Invalid();
                    var name = LocalBranch(branch);
                    if (name.StartsWith('-'))
                        throw Invalid();
                    if (q.Action == "ref-checkout-ff")
                    {
                        var upstream = FindRef(info, target);
                        if (upstream.Name != branch.Upstream ||
                            (await Run(["merge-base", branch.Oid, upstream.Oid], ct)).Trim() != branch.Oid)
                            throw new RepositoryException("The branch cannot be fast-forwarded to its upstream.");
                        args.AddRange(["-C", name, upstream.Oid]);
                    }
                    else
                        args.Add(name);
                }
                if (checkout && options.AutoStash && info.Changes.Any(x => x.Worktree != "?"))
                {
                    commands.Add(new(["stash", "push", "-m", $"SourceGit checkout {q.OperationId}"]));
                    commands.Add(new([..args]));
                    commands.Add(new(["stash", "pop", "--index", "stash@{0}"]));
                }
                else
                    commands.Add(new([..args]));
                break;
            }
            case "ref-rename":
                await ValidateNewRefAsync(target, false, ct);
                commands.Add(new(["branch", "-m", "--", LocalBranch(Local()), target]));
                break;
            case "ref-description":
            {
                var branch = BranchName(FindRef(info, q.SourceRef, q.Right).Name);
                var key = $"branch.{branch}.description";
                commands.Add(new(string.IsNullOrEmpty(q.Message) ?
                    ["config", "--local", "--unset-all", key] : ["config", "--local", key, q.Message]));
                break;
            }
            case "ref-upstream":
            {
                var name = LocalBranch(Local());
                if (target == null)
                    commands.Add(new(["branch", "--unset-upstream", "--", name]));
                else
                {
                    var upstream = FindRef(info, target);
                    if (!upstream.Name.StartsWith("refs/remotes/", StringComparison.Ordinal))
                        throw Invalid();
                    commands.Add(new(["branch", "--set-upstream-to=" + upstream.Name, "--", name]));
                }
                break;
            }
            case "ref-create-tag":
            {
                await ValidateNewRefAsync(target, true, ct);
                var source = Oid(q.Right);
                if (options.Annotated)
                    commands.Add(new(["tag", options.Sign ? "--sign" : "--no-sign", "-a", "-F", "-", "--", target, source],
                        string.IsNullOrWhiteSpace(q.Message) ? target : q.Message));
                else
                    commands.Add(new(["tag", "--no-sign", "--", target, source]));
                if (q.UseRemote)
                    await PushTagsAsync(["refs/tags/" + target], false);
                break;
            }
            case "ref-delete-tags":
            case "ref-delete-branches":
            {
                var names = RefSelection(options.Names);
                if (q.Tips?.Length != names.Length)
                    throw Invalid();
                var selected = names.Select((n, i) => FindRef(info, n, Oid(q.Tips[i]))).ToList();
                if (q.Action == "ref-delete-tags")
                {
                    if (!names.All(n => n.StartsWith("refs/tags/", StringComparison.Ordinal)))
                        throw Invalid();
                    commands.Add(new(["tag", "--delete", "--", ..names.Select(n => n[10..])]));
                    if (q.UseRemote)
                        await PushTagsAsync(names, true);
                    break;
                }

                var local = selected.Where(r => r.Name.StartsWith("refs/heads/", StringComparison.Ordinal)).ToList();
                var upstreams = selected.Except(local).ToList();
                if (q.UseRemote)
                {
                    if (selected.Count != 1 || local.Count != 1 || target != local[0].Upstream)
                        throw Invalid();
                    upstreams.Add(FindRef(info, target));
                }
                if (q.Destination != null)
                {
                    if (selected.Count != 1 || local.Count != 1 ||
                        !info.Worktrees.Any(w => w.Path == q.Destination && w.Branch == local[0].Name))
                        throw Invalid();
                    var removal = await PrepareLayoutAsync(q with { Action = "worktree-remove" }, info, proof, ct);
                    proof = removal.Item1;
                    commands.Add(removal.Item2);
                    review.Add(removal.Item3);
                }
                if (local.Count > 0)
                {
                    if (info.Worktrees.Any(w => names.Contains(w.Branch) && w.Path != q.Destination))
                        throw new RepositoryException("This branch is checked out in a worktree.");
                    commands.Add(new(["branch", q.Force ? "-D" : "-d", "--", ..local.Select(LocalBranch)]));
                }
                foreach (var upstream in upstreams)
                {
                    var remoteName = info.Remotes.Where(n => upstream.Name.StartsWith($"refs/remotes/{n}/", StringComparison.Ordinal))
                        .MaxBy(n => n.Length);
                    if (remoteName == null)
                        throw Invalid();
                    await AddDestinationAsync(remoteName);
                    var remoteRef = "refs/heads/" + upstream.Name[(remoteName.Length + 14)..];
                    if (remoteRef == "refs/heads/HEAD")
                        throw Invalid();
                    // A lease prevents removing a newer branch than the one the user reviewed.
                    string[] push = ["push", "--no-recurse-submodules", "--no-follow-tags",
                        $"--force-with-lease={remoteRef}:{upstream.Oid}", "--", remoteName, ":" + remoteRef];
                    var urls = await Run(["remote", "get-url", "--push", "--all", "--", remoteName], ct);
                    if (urls.TrimEnd('\n').Contains('\n') ||
                        urls != await Run(["remote", "get-url", "--all", "--", remoteName], ct))
                    {
                        commands.Add(new(push));
                        continue;
                    }

                    // Only fetch from a destination already reviewed for push.
                    // A branch deleted by a peer leaves a local tracking ref.
                    review.Add($"If {remoteRef} no longer exists, remove {upstream.Name} locally.");
                    commands.Add(new(push, Execute: async token =>
                    {
                        var match = await Run(["ls-remote", "--heads", "--", remoteName, remoteRef], token);
                        if (match.Length == 0)
                            await _git.RunAsync(["branch", "--remotes", "--delete", "--", upstream.Name[13..]], token, write: true);
                        else
                            await _git.RunAsync(push, token, write: true);
                    }));
                }
                break;
            }
            case "ref-reset-branch":
            {
                var branch = Local();
                if (info.Worktrees.Any(w => w.Branch == branch.Name))
                    throw Invalid();
                if (q.Destination != null)
                {
                    var upstream = FindRef(info, q.Destination, target);
                    if (upstream.Name != branch.Upstream ||
                        (await Run(["merge-base", branch.Oid, upstream.Oid], ct)).Trim() != branch.Oid)
                        throw new RepositoryException("The branch cannot be fast-forwarded to its upstream.");
                }
                commands.Add(new(["branch", "--force", "--", LocalBranch(branch), Oid(target)]));
                break;
            }
            case "ref-reset":
            case "ref-merge":
            case "ref-merge-multiple":
            case "ref-rebase":
            case "ref-cherry-pick":
            case "ref-revert":
                touchesCheckout = true;
                includeUntracked = q.Action == "ref-reset" && options.Mode == "--hard";
                if (includeUntracked)
                    review.Add("Discard local changes. Untracked files in the way may also be removed.");
                commands.Add(RevisionCommand(q, options, info));
                break;
            case "ref-stash-clear":
            {
                // The dashboard limits its stash list. Bind a clear operation
                // to the entire reflog, including older, undisplayed entries.
                var all = await Run(["stash", "list", "--format=%H"], ct);
                proof += Hash(all);
                review.Add($"Remove all {all.Count(c => c == '\n')} stashes, including entries outside the displayed list.");
                commands.Add(new(["stash", "clear"]));
                break;
            }
            case "ref-stash":
            case "ref-stash-apply":
            case "ref-stash-pop":
            case "ref-stash-drop":
            case "ref-stash-branch":
            case "ref-stash-apply-files":
            case "ref-stash-checkout-files":
                touchesCheckout = q.Action != "ref-stash-drop";
                includeUntracked = q.Action == "ref-stash" && (q.Paths != null || options.IncludeUntracked);
                await PrepareStashAsync(q, options, info, commands, review, ct);
                break;
            default:
                throw Invalid();
        }

        if (touchesCheckout)
            proof += Hash(await Run(["diff", "--binary", "--no-ext-diff", "--no-textconv"], ct));
        if (includeUntracked)
        {
            var fingerprints = new System.Text.StringBuilder();
            foreach (var change in info.Changes.Where(c => c.Worktree == "?" && (q.Paths == null || q.Paths.Contains(c.Path))))
            {
                CheckIndexScope(change.Path, info.Changes);
                fingerprints.Append(await WorktreeProofAsync(change.Path, ct));
            }
            proof += Hash(fingerprints.ToString());
        }
        if (commands.Count == 0)
            throw Invalid();
        foreach (var c in commands)
        {
            review.Add("git " + string.Join(' ', c.Args.Select(a => a.Replace("\r", "␍").Replace("\n", "↵").Replace("\t", "⇥"))));
            if (c.Input != null)
            {
                proof += Hash(c.Input);
                if (q.Action == "ref-create-tag")
                    review.Add(c.Input);
            }
        }
        var preview = $"[{info.Branch}]\n" + string.Join('\n', review);
        var command = commands.Count == 1 ? commands[0] : new Command(null, Execute: async token =>
        {
            string createdStash = null;
            foreach (var step in commands)
            {
                if (createdStash != null && step.Args[0] == "stash" &&
                    (await Run(["stash", "list", "-1", "--format=%H"], token)).Trim() != createdStash)
                    throw Stale();
                if (step.Execute != null)
                    await step.Execute(token);
                else
                    await _git.RunAsync(step.Args, token, step.Input, write: true);
                if (step == commands[0] && commands[^1].Args[0] == "stash")
                {
                    createdStash = (await Run(["stash", "list", "-1", "--format=%H"], token)).Trim();
                    if (createdStash.Length == 0 || createdStash == info.StashEntries.FirstOrDefault()?.Oid)
                        throw new RepositoryException("No new stash to reapply.");
                }
            }
        });
        return (proof, command, preview);

        async Task AddDestinationAsync(string remote)
        {
            var destination = await SyncDestinationAsync(remote, true, ct);
            proof += destination.Proof;
            review.Add(destination.Preview);
        }

        async Task PushTagsAsync(string[] tags, bool delete)
        {
            if (info.Remotes.Length == 0)
                throw Invalid();
            var leases = new List<string>();
            if (delete)
            {
                // An annotated tag points to the tag object itself, while the
                // sidebar shows the peeled commit. Leases need the former.
                var refs = await Run(["for-each-ref", "--format=%(refname) %(objectname)", "refs/tags"], ct);
                var objects = refs.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Split(' ', 2)).ToDictionary(parts => parts[0], parts => Oid(parts[1]));
                foreach (var tag in tags)
                    leases.Add($"--force-with-lease={tag}:{objects.GetValueOrDefault(tag) ?? throw Stale()}");
            }
            foreach (var remote in info.Remotes)
            {
                await AddDestinationAsync(remote);
                commands.Add(new(["push", "--no-recurse-submodules", "--no-follow-tags", ..leases, "--", remote,
                    ..tags.Select(t => delete ? ":" + t : t + ":" + t)]));
            }
        }
    }

    private static Command RevisionCommand(Query q, RefOptions options, Reply info)
    {
        var args = new List<string>();
        switch (q.Action)
        {
            case "ref-reset":
                if (options.Mode is not ("--soft" or "--mixed" or "--merge" or "--keep" or "--hard"))
                    throw Invalid();
                return new(["reset", "--no-recurse-submodules", options.Mode, Oid(q.Right), "--"]);
            case "ref-merge":
                args.AddRange(["merge", "--no-edit"]);
                switch (options.Mode)
                {
                    case null or "": break;
                    case "--ff-only" or "--no-ff" or "--squash": args.Add(options.Mode); break;
                    case "--no-ff --no-commit": args.AddRange(["--no-ff", "--no-commit"]); break;
                    default: throw Invalid();
                }
                if (!string.IsNullOrWhiteSpace(q.Message))
                {
                    if (options.Mode is not (null or "" or "--no-ff"))
                        throw Invalid();
                    args.AddRange(["-m", q.Message]);
                }
                args.Add(q.SourceRef == null ? Oid(q.Right) : FindRef(info, q.SourceRef, Oid(q.Right)).Name);
                break;
            case "ref-merge-multiple":
                args.AddRange(["merge", "--no-edit"]);
                if (options.Mode is "octopus" or "ours")
                    args.Add("--strategy=" + options.Mode);
                else if (!string.IsNullOrEmpty(options.Mode))
                    throw Invalid();
                if (options.NoCommit)
                    args.Add("--no-commit");
                if (options.Names == null)
                    args.AddRange(RefSelection(q.Tips).Select(Oid));
                else
                {
                    if (RefSelection(options.Names).Length != q.Tips?.Length)
                        throw Invalid();
                    args.AddRange(options.Names.Select((n, i) => FindRef(info, n, Oid(q.Tips[i])).Name));
                }
                break;
            case "ref-rebase":
                args.AddRange(["rebase", options.AutoStash ? "--autostash" : "--no-autostash"]);
                if (options.NoVerify)
                    args.Add("--no-verify");
                args.Add(Oid(q.Right));
                break;
            case "ref-cherry-pick":
            case "ref-revert":
                args.AddRange([q.Action == "ref-cherry-pick" ? "cherry-pick" : "revert", "--no-edit"]);
                if (options.NoCommit)
                    args.Add("--no-commit");
                if (q.Action == "ref-cherry-pick" && options.AppendSource)
                    args.Add("-x");
                if (options.Mainline != 0)
                {
                    if (options.Mainline < 1 || options.Mainline > 512 || q.Tips?.Length > 1)
                        throw Invalid();
                    args.AddRange(["--mainline", options.Mainline.ToString()]);
                }
                args.AddRange(RefSelection(q.Tips).Select(Oid));
                break;
            default:
                throw Invalid();
        }
        return new([..args]);
    }

    private static StashEntry FindStash(Reply info, Query q)
    {
        // Stash numbers are positions in the reflog, not stable identities.
        var stash = info.StashEntries.Find(x => x.Name == q.Target);
        if (stash == null || stash.Oid != Oid(q.Right))
            throw Stale();
        return stash;
    }

    private async Task PrepareStashAsync(Query q, RefOptions options, Reply info, List<Command> commands,
        List<string> review, CancellationToken ct)
    {
        if (q.Action == "ref-stash")
        {
            var args = new List<string> { "stash", "push" };
            if (options.Mode == "keep-index")
                args.Add("--keep-index");
            else if (options.Mode is not (null or "discard" or "keep-all"))
                throw Invalid();
            if (!string.IsNullOrEmpty(q.Message))
                args.AddRange(["-m", q.Message]);

            var paths = q.Paths;
            if (q.Staged)
            {
                if (paths != null || !info.Changes.Any(x => x.IsStaged))
                    throw Invalid();
                if (await SupportsRefFeatureAsync(2, 35, ct))
                    args.Add("--staged");
                else
                {
                    // Git before 2.35 stashes whole staged files, including
                    // unstaged edits to those paths. Make that explicit.
                    paths = info.Changes.Where(x => x.IsStaged).Select(x => x.Path).ToArray();
                    review.Add("This Git version stashes all edits to the selected staged files.");
                }
            }
            else if (options.IncludeUntracked || paths != null)
            {
                // Unscoped stash -u cleans up with a Git-generated pathspec.
                // --literal-pathspecs prevents that cleanup. Keep it enabled
                // for every command containing client-supplied paths.
                if (paths == null)
                    args.Insert(0, "--no-literal-pathspecs");
                args.Add("--include-untracked");
            }
            if (paths != null)
            {
                args.Add("--");
                foreach (var path in RefSelection(paths))
                {
                    CheckIndexScope(path, info.Changes);
                    var change = info.Changes.Find(x => x.Path == path);
                    if (change == null || change.IsUnmerged || info.Submodules.Exists(x => x.Path == path))
                        throw Stale();
                    args.Add(path);
                    if (change.OriginalPath != null)
                    {
                        CheckIndexScope(change.OriginalPath, info.Changes);
                        args.Add(change.OriginalPath);
                    }
                }
            }
            else if (!info.Changes.Any(x => x.Worktree != "?" || options.IncludeUntracked))
                throw new RepositoryException("No changes to stash.");
            commands.Add(new([..args]));
            if (options.Mode == "keep-all")
                commands.Add(new(["stash", "apply", "--index", "stash@{0}"]));
            return;
        }

        var stash = FindStash(info, q);
        review.Add($"{stash.Name} {stash.Oid} {stash.Message}");
        switch (q.Action)
        {
            case "ref-stash-apply":
            case "ref-stash-pop":
                var verb = q.Action == "ref-stash-pop" ? "pop" : "apply";
                commands.Add(new(options.RestoreIndex ? ["stash", verb, "--index", stash.Name] : ["stash", verb, stash.Name]));
                break;
            case "ref-stash-drop":
                commands.Add(new(["stash", "drop", stash.Name]));
                break;
            case "ref-stash-branch":
                await ValidateNewRefAsync(q.Destination, false, ct);
                commands.Add(new(["stash", "branch", q.Destination, stash.Name]));
                break;
            case "ref-stash-apply-files":
            case "ref-stash-checkout-files":
            {
                var parents = stash.Parents.Split(' ');
                var tracked = await GitChanges.CompareAsync(_git, Oid(parents[0]), stash.Oid, null, ct);
                var extras = parents.Length == 3 ? (await CompareAsync(new() { Right = parents[2] }, ct)).Changes : [];
                var paths = new List<string>();
                var untracked = new List<string>();
                foreach (var path in RefSelection(q.Paths))
                {
                    CheckIndexScope(path, info.Changes);
                    if (tracked.Find(c => c.Path == path) is { } change)
                    {
                        paths.Add(path);
                        if (change.Index == "R")
                        {
                            CheckIndexScope(change.OriginalPath, info.Changes);
                            paths.Add(change.OriginalPath);
                        }
                    }
                    else if (extras.Exists(c => c.Path == path))
                        untracked.Add(path);
                    else
                        throw Invalid();
                }
                if (q.Action == "ref-stash-apply-files")
                {
                    var patch = await StashPatchAsync(stash, paths, untracked, ct);
                    await _git.RunAsync(["apply", "--ignore-whitespace", "--check"], ct, patch);
                    review.AddRange(paths.Concat(untracked).Select(DisplayIndexPath));
                    commands.Add(new(["apply", "--ignore-whitespace"], patch));
                }
                else
                {
                    var indexed = (await Run(["ls-files", "-z", "--", ..paths, ..untracked], ct)).Split('\0').ToHashSet();
                    foreach (var path in paths.Concat(untracked))
                    {
                        if (!indexed.Contains(path) && Path.Exists(Path.Combine(_git.Root, path)))
                            throw new RepositoryException("An untracked file occupies a selected path.");
                    }
                    if (paths.Count > 0)
                        commands.Add(new(["checkout", "--no-recurse-submodules", "--no-overlay", stash.Oid, "--", ..paths]));
                    if (untracked.Count > 0)
                        commands.Add(new(["checkout", "--no-recurse-submodules", "--no-overlay", Oid(parents[2]), "--", ..untracked]));
                }
                break;
            }
            default:
                throw Invalid();
        }
    }

    private async Task<string> StashPatchAsync(StashEntry stash, List<string> tracked, List<string> extras, CancellationToken ct)
    {
        var parents = stash.Parents.Split(' ');
        string[] format = ["--no-color", "--binary", "--full-index", "--no-ext-diff", "--no-textconv",
            "--src-prefix=a/", "--dst-prefix=b/"];
        var patch = tracked is { Count: 0 } ? "" :
            await Run(["diff", ..format, Oid(parents[0]), stash.Oid, "--", ..tracked ?? []], ct);
        if (parents.Length == 3 && extras is not { Count: 0 })
            patch += await Run(["diff-tree", "--root", "--no-commit-id", "-r", "-p", ..format,
                Oid(parents[2]), "--", ..extras ?? []], ct);
        return patch;
    }

    private async Task<bool> SupportsRefFeatureAsync(int major, int minor, CancellationToken ct)
    {
        var parts = (await Run(["--version"], ct)).Split(' ', '.');
        return parts.Length >= 4 && int.TryParse(parts[2], out var m) && int.TryParse(parts[3], out var n) &&
            (m > major || m == major && n >= minor);
    }
}
