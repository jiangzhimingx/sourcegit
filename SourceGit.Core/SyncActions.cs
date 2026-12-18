using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    // An auto-fetch grant is scoped to this open repository. Never inherit
    // unattended network access from local preferences or an earlier tab.
    private readonly Dictionary<string, string> _autoFetch = [];

    private async Task<Reply> ReadSyncAsync(string method, Query q, CancellationToken ct)
    {
        if (method != "sync.remotes")
            throw new RepositoryException("Unsupported remote query.", -32601);
        var names = (await Run(["remote"], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return await WithSyncAsync(new() { Remotes = names, References = [] }, ct);
    }

    private async Task<Reply> WithSyncAsync(Reply info, CancellationToken ct)
    {
        var settings = new Dictionary<string, string>();
        var config = await _git.RunAsync(["config", "-z", "--get-regexp",
            @"^(remote\..*\.(url|pushurl)|branch\..*\.(pushremote|merge))$"], ct, diffExit: true);
        foreach (var entry in config.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('\n');
            if (separator > 0)
                settings.TryAdd(entry[..separator], entry[(separator + 1)..]);
        }

        // get-url is local. Drop grants as soon as the effective destination
        // changes, even when the new configuration is no longer supported.
        foreach (var name in _autoFetch.Keys.ToArray())
        {
            try
            {
                if (!info.Remotes.Contains(name) || (await SyncDestinationAsync(name, false, ct)).Proof != _autoFetch[name])
                    _autoFetch.Remove(name);
            }
            catch (RepositoryException ex) when (ex.Code is -32602 or -32020)
            {
                _autoFetch.Remove(name);
            }
        }

        // Never expose arbitrary configuration values, embedded credentials,
        // or private key paths. An unchanged hidden URL can still be renamed.
        string Url(string key) => !settings.TryGetValue(key, out var value) ? null :
            RemoteInfo.IsSupportedUrl(value) ? value : "[hidden]";
        var details = info.Remotes.Select(name => new RemoteInfo(name,
            Url($"remote.{name}.url") ?? "", Url($"remote.{name}.pushurl"), !_autoFetch.ContainsKey(name))).ToList();

        var tracking = new List<BranchTracking>();
        var refs = info.References.Where(r => !r.Name.StartsWith("refs/tags/", StringComparison.Ordinal)).ToDictionary(x => x.Name);
        foreach (var branch in info.References.Where(r => r.Name.StartsWith("refs/heads/", StringComparison.Ordinal)))
        {
            var name = branch.Name[11..];
            var preferred = settings.GetValueOrDefault($"branch.{name}.pushremote");
            var remote = string.IsNullOrEmpty(preferred) ? null :
                details.Find(r => r.Name == preferred || r.Url == preferred)?.Name;
            var merge = settings.GetValueOrDefault($"branch.{name}.merge");
            if (merge?.StartsWith("refs/heads/", StringComparison.Ordinal) != true ||
                merge.Any(char.IsControl) || merge.Contains(':') || merge.Contains('?'))
                merge = null;

            int ahead = 0, behind = 0;
            string commits = null;
            if (!string.IsNullOrEmpty(branch.Upstream) && refs.TryGetValue(branch.Upstream, out var upstream) &&
                upstream.Oid != branch.Oid)
            {
                var range = $"{Oid(branch.Oid)}...{Oid(upstream.Oid)}";
                var counts = (await Run(["rev-list", "--count", "--left-right", range], ct)).Trim().Split('\t');
                ahead = int.Parse(counts[0]);
                behind = int.Parse(counts[1]);
                // History only decorates commits for the current branch. Keep
                // the per-commit payload bounded even for very old branches.
                if (name == info.Branch)
                    commits = await Run(["rev-list", "--left-right", "-20000", range], ct);
            }
            if (ahead > 0 || behind > 0 || remote != null)
                tracking.Add(new(branch.Name, remote, merge, ahead, behind, commits));
        }
        return info with { RemoteDetails = details, Tracking = tracking };
    }

    private static void RequireRemoteName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 256 || name[0] is '.' or '-' || name.EndsWith('.') ||
            name.Contains("..", StringComparison.Ordinal) || name.EndsWith(".lock", StringComparison.Ordinal) ||
            !name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.'))
            throw Invalid();
    }

    private static string RequireSyncUrl(string url)
    {
        if (!RemoteInfo.IsSupportedUrl(url))
            throw new RepositoryException("Use a supported Git URL without embedded credentials or a query string.", -32602);
        return url;
    }

    private Task<string> SyncConfigAsync(CancellationToken ct) =>
        _git.RunAsync(["config", "-z", "--get-regexp", @"^((remote|url|push|pull|fetch|protocol|http)\.|core\.(sshcommand|gitproxy)$)"],
            ct, diffExit: true);

    // Resolve insteadOf and pushInsteadOf on the server, including every push
    // URL. A ticket must not silently follow a configuration change.
    private async Task<(string Proof, string Preview)> SyncDestinationAsync(string name, bool push, CancellationToken ct)
    {
        if (!_network)
            throw new RepositoryException("Allow network operations to contact a remote.", -32601);
        RequireRemoteName(name);
        var config = (await SyncConfigAsync(ct)).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(x => !x.StartsWith("remote.", StringComparison.Ordinal) || x.StartsWith($"remote.{name}.", StringComparison.Ordinal))
            .ToArray();
        foreach (var entry in config)
        {
            var parts = entry.Split('\n', 2);
            var key = parts[0];
            if (key == $"remote.{name}.vcs" || (push && key == $"remote.{name}.mirror" &&
                !entry.EndsWith("\nfalse", StringComparison.OrdinalIgnoreCase)))
                throw Invalid();
            if ((key == $"remote.{name}.url" || key == $"remote.{name}.pushurl") &&
                (parts.Length != 2 || parts[1].AsSpan().ContainsAny('\n', '\r')))
                throw Invalid();
        }
        var urls = (await Run(push ? ["remote", "get-url", "--push", "--all", "--", name] :
            ["remote", "get-url", "--all", "--", name], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (urls.Length == 0)
            throw Invalid();
        foreach (var url in urls)
            RequireSyncUrl(url);
        return (Hash(string.Join('\0', config) + "\0\0" + string.Join('\0', urls)),
            string.Join('\n', urls.Select(url => $"{name} → {url}")));
    }

    private async Task<(string, Command, string)> PrepareSyncAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        if (q.Expected != null && q.Expected != info.Fingerprint)
            throw Stale();
        if (q.Action == "sync-restore-comparison")
            return await RestoreComparisonAsync(q, info, proof, ct);
        var options = q.Sync ?? new();
        var all = options.AllRemotes;
        if (all && (q.Action is not ("sync-fetch" or "sync-push-tag") || q.Target != null || info.Remotes.Length == 0))
            throw Invalid();
        var remotes = all ? info.Remotes : [q.Target];
        if (q.Action == "sync-auto-fetch")
            remotes = info.Remotes.Where(_autoFetch.ContainsKey).ToArray();
        var steps = new List<string[]>();
        var guards = new Dictionary<int, (string Name, bool Push, string Proof)>();
        string firstFetch = null;
        var review = new List<string> { $"[{info.Branch}] {q.Action}" };
        void Step(params string[] args)
        {
            steps.Add(args);
            review.Add("git " + string.Join(' ', args));
        }

        foreach (var name in remotes)
        {
            RequireRemoteName(name);
            if (q.Action == "sync-add-remote" ? info.Remotes.Contains(name) : !info.Remotes.Contains(name))
                throw Invalid();

            if (q.Action is "sync-add-remote" or "sync-edit-remote" or "sync-set-push-url" or "sync-delete-remote")
            {
                proof += Hash(await SyncConfigAsync(ct));
                var current = info.RemoteDetails.Find(x => x.Name == name);
                if (current != null)
                {
                    review.Add($"{name} → {current.Url}");
                    if (current.PushUrl != null)
                        review.Add($"{name} (push) → {current.PushUrl}");
                }
                switch (q.Action)
                {
                    case "sync-add-remote":
                        Step("remote", "add", name, RequireSyncUrl(q.Url));
                        if (options.InitialFetch)
                        {
                            if (!_network)
                                throw Invalid();
                            // --get-url performs only local URL expansion.
                            var url = RequireSyncUrl((await Run(["ls-remote", "--get-url", "--", q.Url], ct)).TrimEnd('\n'));
                            proof += Hash(url);
                            firstFetch = $"{name} → {url}";
                            review.Add(firstFetch);
                            Step("fetch", "--no-recurse-submodules", options.NoTags ? "--no-tags" : "--tags", name);
                        }
                        break;
                    case "sync-edit-remote":
                        var updated = q.Destination ?? name;
                        RequireRemoteName(updated);
                        if (updated != name)
                        {
                            if (info.Remotes.Contains(updated))
                                throw Invalid();
                            Step("remote", "rename", name, updated);
                        }
                        if (q.Url != null)
                            Step("remote", "set-url", updated, RequireSyncUrl(q.Url));
                        if (options.ResetPushUrl && current.PushUrl != null)
                            Step("config", "--local", "--unset-all", $"remote.{updated}.pushurl");
                        break;
                    case "sync-set-push-url":
                        if (options.ResetPushUrl)
                            Step("config", "--local", "--unset-all", $"remote.{name}.pushurl");
                        else
                            Step("remote", "set-url", "--push", name, RequireSyncUrl(q.Url));
                        break;
                    case "sync-delete-remote":
                        Step("remote", "remove", name);
                        break;
                }
                continue;
            }

            var push = q.Action is "sync-push" or "sync-push-tag" or "sync-push-revision";
            var destination = await SyncDestinationAsync(name, push, ct);
            if (steps.Count > 0)
                guards[steps.Count] = (name, push, destination.Proof);
            proof += destination.Proof;
            review.Add(destination.Preview);
            switch (q.Action)
            {
                case "sync-set-auto-fetch":
                    var disable = options.DisableAutoFetch;
                    review.Add(disable ? "Disable auto-fetch for this session." :
                        "Allow periodic git fetch --no-recurse-submodules until the configuration changes or the session closes.");
                    return (proof, new([], Execute: _ =>
                    {
                        if (disable)
                            _autoFetch.Remove(name);
                        else
                            _autoFetch[name] = destination.Proof;
                        return Task.CompletedTask;
                    }), string.Join('\n', review));
                case "sync-auto-fetch":
                    if (_autoFetch[name] != destination.Proof)
                    {
                        _autoFetch.Remove(name);
                        throw new RepositoryException("Remote configuration changed. Enable auto-fetch again to approve it.");
                    }
                    Step("fetch", "--no-recurse-submodules", name);
                    break;
                case "sync-fetch":
                    var tags = options.NoTags ? "--no-tags" : "--tags";
                    Step("fetch", "--no-recurse-submodules", tags, q.Force ? "--force" : "--no-force", name);
                    break;
                case "sync-prune":
                    Step("remote", "prune", name);
                    break;
                case "sync-fetch-into":
                case "sync-pull":
                    var prefix = $"refs/remotes/{name}/";
                    if (q.SourceRef?.StartsWith(prefix, StringComparison.Ordinal) != true ||
                        q.SourceRef == prefix + "HEAD" || !info.References.Any(x => x.Name == q.SourceRef) ||
                        q.Destination?.StartsWith("refs/heads/", StringComparison.Ordinal) != true ||
                        !info.References.Any(x => x.Name == q.Destination))
                        throw Invalid();
                    var branch = "refs/heads/" + q.SourceRef[prefix.Length..];
                    if (q.Action == "sync-fetch-into")
                    {
                        if (info.Worktrees.Any(w => w.Branch == q.Destination))
                            throw Invalid();
                        Step("fetch", "--no-recurse-submodules", name, $"{branch}:{q.Destination}");
                        break;
                    }
                    if (q.Destination != "refs/heads/" + info.Branch || (options.DiscardChanges && options.AutoStash))
                        throw Invalid();
                    return await PreparePullAsync(info, options, proof, review, name, branch, ct);
                case "sync-push-tag":
                    if (q.SourceRef?.StartsWith("refs/tags/", StringComparison.Ordinal) != true ||
                        !info.References.Any(x => x.Name == q.SourceRef))
                        throw Invalid();
                    Step("push", "--no-recurse-submodules", "--no-follow-tags", name, $"{q.SourceRef}:{q.SourceRef}");
                    break;
                case "sync-push":
                case "sync-push-revision":
                    Step(await SyncPushAsync(q, info, options, review, ct));
                    break;
                default:
                    throw Invalid();
            }
        }

        if (steps.Count == 0)
            throw Invalid();
        async Task Execute(CancellationToken token)
        {
            for (int i = 0; i < steps.Count; i++)
            {
                try
                {
                    // Earlier steps may have run hooks or changed conditional includes.
                    if (i == 1 && firstFetch != null && (await SyncDestinationAsync(q.Target, false, token)).Preview != firstFetch)
                        throw Stale();
                    if (guards.TryGetValue(i, out var guard) &&
                        (await SyncDestinationAsync(guard.Name, guard.Push, token)).Proof != guard.Proof)
                        throw Stale();
                    await _git.RunAsync(steps[i], token, write: true);
                }
                catch (RepositoryException ex) when (steps.Count > 1)
                {
                    throw new RepositoryException($"Completed {i} of {steps.Count} steps. {review[0]}\n{ex.Message}", ex.Code);
                }
            }
        }
        return (proof, new([], Execute: Execute), string.Join('\n', review));
    }

    private async Task<string[]> SyncPushAsync(Query q, Reply info, SyncOptions options, List<string> review, CancellationToken ct)
    {
        if (q.Destination?.StartsWith("refs/heads/", StringComparison.Ordinal) != true ||
            q.Destination.Length > 1024 || q.Destination.Contains('\0') || q.Destination[11..].StartsWith('-') ||
            q.Destination == "refs/heads/HEAD")
            throw Invalid();
        await Run(["check-ref-format", q.Destination], ct);
        var args = new List<string> { "push", "--no-follow-tags" };
        string source;
        if (q.Action == "sync-push-revision")
        {
            source = Oid(q.Right);
            if ((await Run(["cat-file", "-t", source], ct)).Trim() != "commit")
                throw Invalid();
        }
        else
        {
            source = q.SourceRef;
            if (source?.StartsWith("refs/heads/", StringComparison.Ordinal) != true ||
                info.References.Find(x => x.Name == source) is not { } local)
                throw Invalid();
            review.Add($"{source} {local.Oid}");
            if (options.AllTags)
                args.Add("--tags");
            if (options.NoVerify)
                args.Add("--no-verify");
            if (q.Track)
                args.Add("--set-upstream");
        }
        args.Add(options.CheckSubmodules ? "--recurse-submodules=check" : "--no-recurse-submodules");
        var tracking = $"refs/remotes/{q.Target}/{q.Destination[11..]}";
        var expected = info.References.Find(x => x.Name == tracking)?.Oid;
        review.Add($"{q.Destination} · {expected ?? "(new)"}");
        // An empty expected value means the branch must still be absent.
        if (q.Force)
            args.Add($"--force-with-lease={q.Destination}:{expected}");
        args.Add(q.Target);
        args.Add($"{source}:{q.Destination}");
        return [..args];
    }

    private async Task<(string, Command, string)> PreparePullAsync(Reply info, SyncOptions options, string proof,
        List<string> review, string name, string source, CancellationToken ct)
    {
        // Fetch first. Never discard work or create a stash if the server
        // cannot contact the upstream. Check the worktree again after fetch.
        string[] fetch = ["fetch", "--no-recurse-submodules", name, source];
        var integrate = options.UseRebase ? "rebase" : "merge";
        var tracked = info.Changes.Where(x => x.Worktree != "?").ToList();
        var stash = options.AutoStash && tracked.Count > 0;
        var discard = options.DiscardChanges && tracked.Count > 0;
        var original = await PullSnapshotAsync(ct);
        review.Add("git " + string.Join(' ', fetch));
        if (discard || stash)
        {
            review.Add(discard ? "Discard staged and unstaged changes before integration:" : "Stash and reapply:");
            review.AddRange(tracked.Select(x => x.Label));
        }
        review.Add($"git {integrate} FETCH_HEAD → {info.Branch} ({info.Head})");

        async Task Execute(CancellationToken token)
        {
            await _git.RunAsync(fetch, token, write: true);
            if (await PullSnapshotAsync(token) != original || InProgress() != "ready")
                throw Stale();
            var head = Oid((await Run(["rev-parse", "--verify", "FETCH_HEAD^{commit}"], token)).Trim());
            string saved = null;
            if (discard)
                await _git.RunAsync(["restore", "--source=HEAD", "--staged", "--worktree", "--", "."], token, write: true);
            if (stash)
            {
                await _git.RunAsync(["stash", "push", "-m", "PULL_AUTO_STASH"], token, write: true);
                var top = (await Run(["stash", "list", "--format=%H", "-1"], token)).Trim();
                if (top.Length != 0 && top != info.StashEntries.FirstOrDefault()?.Oid)
                    saved = top;
            }
            try
            {
                await _git.RunAsync(options.UseRebase ? ["rebase", head] :
                    ["merge", "--no-edit", "--no-stat", head], token, write: true);
                if (saved != null)
                {
                    if ((await Run(["stash", "list", "--format=%H", "-1"], token)).Trim() != saved)
                        throw Stale();
                    await _git.RunAsync(["stash", "pop", "--index", "stash@{0}"], token, write: true);
                }
            }
            catch (RepositoryException ex) when (saved != null)
            {
                throw new RepositoryException($"{ex.Message}\nLocal changes are saved in stash {saved}.", ex.Code);
            }
        }
        return (proof + original, new([], Execute: Execute), string.Join('\n', review));
    }

    private async Task<string> PullSnapshotAsync(CancellationToken ct) =>
        Hash(await Run(["symbolic-ref", "HEAD"], ct) + await Run(["rev-parse", "--verify", "HEAD"], ct) +
             await Run(["status", "--porcelain=v2", "-z", "-uall"], ct) +
             await Run(["ls-files", "--stage", "-z"], ct) + await Run(["diff", "--binary", "--no-ext-diff", "--no-textconv"], ct) +
             await Run(["stash", "list", "--format=%H", "-1"], ct));
}
