using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using SourceGit.Contracts;

namespace SourceGit.ViewModels
{
    public partial class Repository
    {
        private Dictionary<string, BranchTracking> _remoteTracking;

        internal BranchTracking GetRemoteTracking(Models.Branch branch)
            => branch.FullName == null ? null : _remoteTracking?.GetValueOrDefault(branch.FullName);

        internal Task<bool> RestoreComparisonAsync(List<Models.Change> changes, string left, string right, bool useLeft)
            => Remote.Workspace == this && CanEdit
                ? Remote.WriteAsync(new()
                {
                    Action = "sync-restore-comparison",
                    Left = left,
                    Right = right,
                    Target = useLeft ? "left" : "right",
                    Paths = changes.Select(c => c.Path).ToArray(),
                })
                : Task.FromResult(false);

        private void UpdateSyncModels(Reply info, List<Models.Branch> branches)
        {
            Remotes = info.RemoteDetails.ConvertAll(r => new Models.Remote
            {
                Name = r.Name,
                URL = r.Url,
                PushURL = r.PushUrl,
                DisableAutoFetch = r.DisableAutoFetch,
            });

            _remoteTracking = info.Tracking.ToDictionary(x => x.Name);
            var known = branches.Select(b => b.FullName).ToHashSet();
            foreach (var branch in branches)
            {
                if (!branch.IsLocal)
                    continue;

                branch.IsUpstreamGone = !string.IsNullOrEmpty(branch.Upstream) && !known.Contains(branch.Upstream);
                if (!_remoteTracking.TryGetValue(branch.FullName, out var tracking))
                    continue;

                branch.RemoteAheadCount = tracking.Ahead;
                branch.RemoteBehindCount = tracking.Behind;
                if (string.IsNullOrEmpty(tracking.Commits))
                    continue;

                foreach (var line in tracking.Commits.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line[0] == '<')
                        branch.Ahead.Add(line[1..]);
                    else if (line[0] == '>')
                        branch.Behind.Add(line[1..]);
                }
            }
        }

        internal async void TryAutoFetch()
        {
            if (IsLocal || IsAutoFetching || !CanSync || !Preferences.Instance.EnableAutoFetch ||
                !CanManageLayout() || !Remotes.Exists(r => !r.DisableAutoFetch) ||
                DateTime.Now < _lastFetchTime.AddMinutes(Math.Max(1, Preferences.Instance.AutoFetchInterval)))
                return;

            IsAutoFetching = true;
            try
            {
                // The server only accepts auto-fetch for destinations approved
                // through sync-set-auto-fetch in this exact repository session.
                await Remote.WriteAsync(new() { Action = "sync-auto-fetch" });
            }
            finally
            {
                MarkFetched();
                IsAutoFetching = false;
            }
        }
    }
}
