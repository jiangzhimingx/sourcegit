using System.Text.Json;
using SourceGit.Contracts;

namespace SourceGit.Core;

public sealed partial class RepositorySession
{
    private static readonly string[] ConfigKeys =
        ["user.name", "user.email", "user.signingkey", "commit.gpgsign", "tag.gpgsign", "http.proxy", "fetch.prune"];

    private async Task<Dictionary<string, string>> ReadToolConfigAsync(string[] source, string pattern, CancellationToken ct)
    {
        var raw = await _git.RunAsync(["config", ..source, "--null", "--get-regexp", pattern], ct, diffExit: true);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in raw.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var newline = pair.IndexOf('\n');
            if (newline > 0)
                result[pair[..newline]] = pair[(newline + 1)..];
        }
        return result;
    }

    private static bool WebUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0;

    private const int SettingsLimit = 512 * 1024;

    private async Task<Reply> ReadSettingsAsync(CancellationToken ct)
    {
        var local = await ReadToolConfigAsync(["--local"], @"^(user|commit|tag|fetch|http|issuetracker)\.", ct);
        var config = local.Where(kv => ConfigKeys.Contains(kv.Key) &&
            (kv.Key != "http.proxy" || (WebUrl(kv.Value) && kv.Value.IndexOfAny(['?', '#', '@']) < 0)))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        var trackers = new List<Tracker>();
        void AddRules(Dictionary<string, string> source, bool shared)
        {
            foreach (var (key, pattern) in source)
            {
                if (!key.StartsWith("issuetracker.", StringComparison.Ordinal) || !key.EndsWith(".regex", StringComparison.Ordinal))
                    continue;
                if (key.Length <= 19)
                    continue;
                var name = key[13..^6];
                if (source.TryGetValue($"issuetracker.{name}.url", out var url) && WebUrl(url))
                    trackers.Add(new(name, pattern, url, shared));
            }
        }
        AddRules(local, false);
        var shared = Path.Combine(_git.Root, ".issuetracker");
        string sharedHash = "";
        if (File.Exists(shared))
        {
            sharedHash = await WorktreeFile.HashAsync(_git.Root, ".issuetracker", ct);
            AddRules(await ReadToolConfigAsync(["--file", shared], "^issuetracker\\.", ct), true);
        }
        var file = Path.Combine(_common, "sourcegit.settings");
        var settings = File.Exists(file)
            ? Git.Encoding.GetString(await WorktreeFile.ReadAsync(_common, "sourcegit.settings", SettingsLimit, ct)) : "{}";
        return new()
        {
            Options = new(config, settings, [..trackers]),
            Fingerprint = Hash(settings) + sharedHash + Hash(await Run(["config", "--local", "-z", "--list"], ct))
        };
    }

    private async Task<(string, Command, string)> PrepareSettingsAsync(Query q, string proof, CancellationToken ct)
    {
        var prior = await ReadSettingsAsync(ct);
        if (q.SourceRef != prior.Fingerprint)
            throw Stale();
        var current = prior.Options;
        var next = q.Options;
        if (next?.Config == null || next.Settings == null || next.Trackers is not { Length: <= 128 } ||
            Git.Encoding.GetByteCount(next.Settings) > SettingsLimit)
            throw Invalid();
        try
        {
            using var json = JsonDocument.Parse(next.Settings);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
                throw Invalid();
        }
        catch (JsonException) { throw Invalid(); }

        List<string[]> commands = [];
        List<string> descriptions = [];
        foreach (var (key, value) in next.Config)
        {
            if (!ConfigKeys.Contains(key) || value == null || value.Length > 1024 || value.Any(char.IsControl) ||
                (key is "commit.gpgsign" or "tag.gpgsign" or "fetch.prune" && value is not ("true" or "false")) ||
                (key == "http.proxy" && value.Length != 0 && (!WebUrl(value) || value.IndexOfAny(['?', '#', '@']) >= 0)))
                throw Invalid();
            if (current.Config.GetValueOrDefault(key, "") == value)
                continue;
            commands.Add(value.Length == 0 ? ["config", "--local", "--unset-all", key] : ["config", "--local", "--replace-all", key, value]);
            descriptions.Add(value.Length == 0 ? "unset " + key : key + " = " + value);
        }
        var shared = Path.Combine(_git.Root, ".issuetracker");
        string[] Target(bool tracked) => tracked ? ["--file", shared] : ["--local"];
        var names = new HashSet<(string, bool)>();
        foreach (var rule in next.Trackers)
        {
            if (rule?.Name is not { Length: > 0 and <= 120 } || rule.Name.Any(char.IsControl) ||
                rule.Pattern is not { Length: > 0 and <= 1024 } || rule.Pattern.Contains('\0') ||
                !WebUrl(rule.Url) || rule.Url.Length > 2048 || !names.Add((rule.Name, rule.Shared)))
                throw Invalid();
            if (!current.Trackers.Contains(rule))
            {
                commands.Add(["config", ..Target(rule.Shared), "--replace-all", $"issuetracker.{rule.Name}.regex", rule.Pattern]);
                commands.Add(["config", ..Target(rule.Shared), "--replace-all", $"issuetracker.{rule.Name}.url", rule.Url]);
                descriptions.Add($"{(rule.Shared ? ".issuetracker" : "git config")} · {rule.Name} → {rule.Url}");
            }
        }
        foreach (var rule in current.Trackers.Where(r => !names.Contains((r.Name, r.Shared))))
        {
            commands.Add(["config", ..Target(rule.Shared), "--remove-section", "issuetracker." + rule.Name]);
            descriptions.Add("Remove issue tracker " + rule.Name);
        }
        if (new FileInfo(shared).LinkTarget != null)
            throw Invalid();
        if (next.Settings != current.Settings)
            descriptions.Add("sourcegit.settings");
        if (descriptions.Count == 0)
            throw Invalid();
        return (proof + prior.Fingerprint, new(null, Execute: async token =>
        {
            foreach (var command in commands)
                await _git.RunAsync(command, token, write: true);
            if (next.Settings != current.Settings)
            {
                var dest = Path.Combine(_common, "sourcegit.settings");
                var tmp = dest + "." + Guid.NewGuid().ToString("N");
                try
                {
                    await File.WriteAllTextAsync(tmp, next.Settings, token);
                    File.Move(tmp, dest, true);
                }
                finally
                {
                    File.Delete(tmp);
                }
            }
        }), string.Join('\n', descriptions));
    }
}
