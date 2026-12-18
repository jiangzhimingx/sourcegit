using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    private async Task<ToolState> ToolStateAsync(CancellationToken ct)
    {
        var config = await ReadToolConfigAsync(["--local"], "^gitflow\\.(branch|prefix)\\.", ct);
        string Get(string key) => config.GetValueOrDefault("gitflow." + key, "");
        string Base(bool parent) => config.Keys.Where(k => k.StartsWith("gitflow.branch.", StringComparison.Ordinal)
            && k.EndsWith(".type", StringComparison.Ordinal) && config[k] == "base" &&
            config.ContainsKey(k[..^4] + "parent") == parent).Select(k => k[15..^5]).FirstOrDefault();
        string Prefix(string type) => config.GetValueOrDefault($"gitflow.branch.{type}.prefix", Get("prefix." + type));
        var flow = new FlowSettings(Base(false) ?? Get("branch.master"), Base(true) ?? Get("branch.develop"),
            Prefix("feature"), Prefix("release"), Prefix("hotfix"), Get("prefix.versiontag"));
        string[] bisect = InProgress() != "bisect" ? null :
            (await Run(["for-each-ref", "--format=%(refname) %(objectname)", "refs/bisect"], ct))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return new(flow, bisect);
    }

    private async Task<Reply> ReadToolAsync(string method, Query q, CancellationToken ct)
    {
        switch (method)
        {
            case "tool.archive":
                return new() { Data = await _git.RunBytesAsync(["archive", "--format=zip", Oid(q.Right)], ct, MediaLimits.Export) };
            case "tool.patch":
                if (q.Tips is not { Length: > 0 and <= 512 })
                    throw Invalid();
                var patch = await _git.RunBytesAsync(["format-patch", "--stdout", "--no-walk=unsorted", "--root",
                    "--binary", "--no-ext-diff", "--no-textconv", ..q.Tips.Select(Oid), "--"], ct, MediaLimits.Export);
                return new() { Data = patch, Size = patch.Length };
            case "tool.rebase":
                return await RebaseListAsync(Oid(q.Right), ct);
            case "tool.settings":
                return await ReadSettingsAsync(ct);
            case "tool.authors":
                var authors = await Run(["log", "-100000", "--all", "--no-show-signature", "--format=%aN±%aE"], ct);
                return new() { Text = string.Join('\n', authors.Split('\n', StringSplitOptions.RemoveEmptyEntries).Distinct()) };
            case "tool.template":
                var config = await ReadToolConfigAsync([], "^commit\\.template$", ct);
                if (!config.TryGetValue("commit.template", out var file))
                    return new();
                if (file.StartsWith("~/", StringComparison.Ordinal))
                    file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), file[2..]);
                var absolute = Path.GetFullPath(file, _git.Root);
                return new() { Text = Git.Encoding.GetString(await WorktreeFile.ReadAsync(
                    Path.GetDirectoryName(absolute), Path.GetFileName(absolute), 65536, ct)) };
            default:
                throw Invalid();
        }
    }

    private async Task<(string, Command, string)> PrepareToolAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        if (q.Expected != null && q.Expected != info.Fingerprint)
            throw Stale();
        var action = q.Action;
        if (action == "tool-settings")
            return await PrepareSettingsAsync(q, proof, ct);
        if (action == "tool-gc")
            return (proof, new(["gc", "--prune=now"]), "git gc --prune=now\nRemove unreachable objects immediately.");

        proof += Hash(await Run(["diff", "--binary", "--no-ext-diff", "--no-textconv"], ct));
        switch (action)
        {
            case "tool-bisect-start" when info.State == "ready" && info.Changes.Count == 0:
                return (proof, new(["bisect", "start"]), "git bisect start");
            case "tool-bisect-bad" or "tool-bisect-good" or "tool-bisect-skip" or "tool-bisect-reset" when info.State == "bisect":
                var step = action["tool-bisect-".Length..];
                List<string> bisect = ["bisect", step];
                if (step != "reset" && q.Right != null)
                    bisect.Add(Oid(q.Right));
                return (proof, new([..bisect]), $"git {string.Join(' ', bisect)}\nHEAD {info.Head}");
            case "tool-apply" or "tool-am":
                if (q.Patch is not { Length: > 0 and <= 2949120 } || q.Target is not ("nowarn" or "warn" or "error" or "error-all"))
                    throw Invalid();
                var patch = Git.Encoding.GetString(q.Patch);
                if (patch.Contains('\0'))
                    throw Invalid();
                List<string> args = [action == "tool-am" ? "am" : "apply",
                    q.IgnoreWhitespace ? "--ignore-whitespace" : "--whitespace=" + q.Target];
                if (q.ThreeWay)
                    args.Add("--3way");
                var stat = await _git.RunAsync(["apply", "--stat", "--summary"], ct, patch);
                if (action == "tool-apply" && !q.ThreeWay)
                    await _git.RunAsync([..args, "--check"], ct, patch);
                return (proof, new([..args], patch), $"git {string.Join(' ', args)}\n{stat}\nSHA-256 {Hash(patch)}");
            case "tool-flow-init" or "tool-flow-start" or "tool-flow-finish":
                return await PrepareFlowAsync(q, info, proof, ct);
            case "tool-custom":
                return await PrepareCustomAsync(q, proof, ct);
            case "tool-rebase":
                return await PrepareRebaseAsync(q, info, proof, ct);
            default:
                throw Invalid();
        }
    }

    // A repository may name an action but cannot nominate its executable.
    // Only helpers separately provisioned by the SSH account are eligible.
    private async Task<(string, Command, string)> PrepareCustomAsync(Query q, string proof, CancellationToken ct)
    {
        var name = q.Target;
        if (!_network || string.IsNullOrWhiteSpace(name) || name.StartsWith('.') ||
            name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-')) ||
            q.Message?.Any(char.IsControl) == true)
            throw Invalid();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var actions = Path.Combine(home, ".sourcegit-server", "actions");
        var path = Path.Combine(actions, name);
        if (!Path.IsPathFullyQualified(home) || !OperatingSystem.IsLinux() || !File.Exists(path) ||
            new FileInfo(path).LinkTarget != null ||
            (File.GetUnixFileMode(path) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
            throw new RepositoryException("Install a trusted executable named " + name + " in ~/.sourcegit-server/actions/ first.");
        var digest = await WorktreeFile.HashAsync(home, ".sourcegit-server/actions/" + name, ct);
        var arguments = q.Message ?? "";
        return (proof + digest, new(null, Execute: async token =>
        {
            _git.Identity.Verify();
            if (await WorktreeFile.HashAsync(home, ".sourcegit-server/actions/" + name, token) != digest)
                throw Stale();
            await new Git(_git.Root, path).RunAsync([arguments], token, write: true);
        }), $"Run as the SSH user in {_git.Root}\n{path} {arguments}");
    }

    private async Task<(string, Command, string)> PrepareFlowAsync(Query q, Reply info, string proof, CancellationToken ct)
    {
        static string Part(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 240 || name.StartsWith('-') ||
                name.Any(c => !(char.IsLetterOrDigit(c) || c is '/' or '-' or '_' or '.')) || name.Contains(".."))
                throw Invalid();
            return name;
        }
        bool HasBranch(string name) => info.References.Any(r => r.Name == "refs/heads/" + name);
        var steps = new List<string[]>();
        var flow = info.Tools.Flow;
        proof += Hash(flow.ToString());
        if (q.Action == "tool-flow-init")
        {
            var f = q.Flow ?? throw Invalid();
            if (info.Head == "(initial)" || f.Production == f.Development)
                throw Invalid();
            foreach (var name in new[] { f.Production, f.Development })
            {
                await Run(["check-ref-format", "--branch", Part(name)], ct);
                if (!HasBranch(name))
                    steps.Add(["branch", name, info.Head]);
            }
            Part(f.Feature);
            Part(f.Release);
            Part(f.Hotfix);
            if (!string.IsNullOrEmpty(f.Tag))
                Part(f.Tag);
            var version = await Run(["flow", "version"], ct);
            if (version.Contains("next", StringComparison.OrdinalIgnoreCase) || version.StartsWith("git-flow version 2", StringComparison.Ordinal))
            {
                steps.Add(["flow", "init", "--preset=classic", "--main=" + f.Production, "--develop=" + f.Development,
                    "--feature=" + f.Feature, "--bugfix=bugfix/", "--release=" + f.Release, "--hotfix=" + f.Hotfix,
                    "--support=support/", "--tag=" + f.Tag]);
            }
            else
            {
                foreach (var (key, value) in new[] { ("branch.master", f.Production), ("branch.develop", f.Development),
                    ("prefix.feature", f.Feature), ("prefix.release", f.Release), ("prefix.hotfix", f.Hotfix),
                    ("prefix.bugfix", "bugfix/"), ("prefix.support", "support/"), ("prefix.versiontag", f.Tag ?? "") })
                    steps.Add(["config", "--local", "gitflow." + key, value]);
                steps.Add(["flow", "init", "-d"]);
            }
        }
        else
        {
            var prefix = q.FlowType switch
            {
                "feature" => flow.Feature,
                "release" => flow.Release,
                "hotfix" => flow.Hotfix,
                _ => throw Invalid()
            };
            string name = Part(q.Target);
            await Run(["check-ref-format", "--branch", Part(prefix) + name], ct);
            if (q.Action == "tool-flow-start" && HasBranch(Part(q.SourceRef)) && !HasBranch(prefix + name))
                steps.Add(["flow", q.FlowType, "start", name, q.SourceRef]);
            else if (q.Action == "tool-flow-finish" && HasBranch(prefix + name))
            {
                List<string> args = ["flow", q.FlowType, "finish"];
                if (q.FlowRebase)
                    args.Add("--rebase");
                if (q.FlowSquash)
                    args.Add("--squash");
                if (q.FlowKeep)
                    args.Add("--keep");
                steps.Add([..args, name]);
            }
            else
                throw Invalid();
        }
        return (proof, new(null, Execute: async token =>
        {
            foreach (var args in steps)
                await _git.RunAsync(args, token, write: true);
        }), string.Join('\n', steps.Select(s => "git " + string.Join(' ', s))));
    }
}
