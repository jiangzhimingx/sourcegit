using System;
using System.Text.Json;
using System.Threading.Tasks;

using SourceGit.Contracts;

namespace SourceGit.ViewModels
{
    public partial class Repository
    {
        internal string RemoteConventionalTypes { get; private set; }

        internal Reply RemoteOptions { get; private set; }

        internal async Task<bool> LoadOptionsAsync()
        {
            var loaded = false;
            await Remote.ReadAsync(async () =>
            {
                var reply = await Remote.CallAsync("tool.settings", new());
                var settings = JsonSerializer.Deserialize(reply.Options.Settings, JsonCodeGen.Default.RepositorySettings);
                if (settings?.CommitTemplates == null || settings.CustomActions == null)
                    throw new RepositoryException("Invalid sourcegit.settings.");
                _settings = settings;
                RemoteOptions = reply;
                IssueTrackers.Clear();
                foreach (var rule in reply.Options.Trackers)
                    IssueTrackers.Add(new()
                    {
                        Name = rule.Name,
                        IsShared = rule.Shared,
                        RegexString = rule.Pattern,
                        URLTemplate = rule.Url,
                    });
                loaded = true;
                RemoteConventionalTypes = null;
                var path = settings.ConventionalTypesOverride;
                if (string.IsNullOrWhiteSpace(path) || IsBare)
                    return;
                var prefix = Remote.Root.TrimEnd('/') + "/";
                if (path.StartsWith(prefix, StringComparison.Ordinal))
                    path = path[prefix.Length..];
                var types = await RemoteMedia.ReadAsync(Remote, new() { Path = path });
                if (types.Data != null)
                    RemoteConventionalTypes = System.Text.Encoding.UTF8.GetString(types.Data);
            });
            return loaded;
        }

        private void UpdateTools(Reply info)
        {
            var flow = info.Tools.Flow;
            GitFlow = new()
            {
                ProductionBranch = flow.Production,
                DevelopmentBranch = flow.Development,
                FeaturePrefix = flow.Feature,
                ReleasePrefix = flow.Release,
                HotfixPrefix = flow.Hotfix,
            };
            if (info.Tools.Bisect == null)
            {
                _histories.Bisect = null;
                BisectState = Models.BisectState.None;
                return;
            }

            var bisect = new Models.Bisect();
            foreach (var entry in info.Tools.Bisect)
            {
                var parts = entry.Split(' ', 2);
                if (parts[0].StartsWith("refs/bisect/bad", StringComparison.Ordinal))
                    bisect.Bads.Add(parts[1]);
                else if (parts[0].StartsWith("refs/bisect/good", StringComparison.Ordinal))
                    bisect.Goods.Add(parts[1]);
                else if (parts[0].StartsWith("refs/bisect/skip", StringComparison.Ordinal))
                    bisect.Skipped.Add(parts[1]);
            }
            _histories.Bisect = bisect;
            BisectState = bisect.Bads.Count == 0 ? Models.BisectState.WaitingForFirstBad :
                (bisect.Bads.Contains(info.Head) || bisect.Goods.Contains(info.Head) || bisect.Skipped.Contains(info.Head)) ?
                    Models.BisectState.WaitingForCheckoutAnother :
                bisect.Goods.Count == 0 ? Models.BisectState.WaitingForFirstGood : Models.BisectState.WaitingForMark;
        }
    }
}
