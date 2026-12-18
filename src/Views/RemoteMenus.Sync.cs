using System;
using System.Collections.Generic;

using Avalonia.Controls;

namespace SourceGit.Views
{
    internal static partial class RemoteMenus
    {
        private static void SyncPopup(ContextMenu menu, ViewModels.Repository repo, string title, string icon,
            Func<ViewModels.Popup> create, bool enabled)
        {
            var item = new MenuItem { Header = title, Icon = menu.CreateMenuIcon(icon), IsEnabled = enabled };
            item.Click += (_, e) =>
            {
                if (repo.Remote.Workspace == repo && repo.CanManageLayout())
                    repo.ShowPopup(create());
                e.Handled = true;
            };
            menu.Items.Add(item);
        }

        private static void Sync(Control owner, ViewModels.RemoteRepository remote, string name)
        {
            var repo = remote.Workspace;
            var target = repo?.Remotes.Find(r => r.Name == name);
            if (target == null)
                return;

            var menu = new ContextMenu();
            var writable = remote.CanWrite && remote.State == "ready";
            Custom(menu, repo, Models.CustomActionScope.Remote, target);
            SyncPopup(menu, repo, App.Text("RemoteCM.Fetch"), "Icons.Fetch",
                () => new ViewModels.Fetch(repo, target), remote.CanSync);
            SyncPopup(menu, repo, App.Text("RemoteCM.Prune"), "Icons.Clean",
                () => new ViewModels.PruneRemote(repo, target), remote.CanSync);

            if (ViewModels.Preferences.Instance.EnableAutoFetch)
            {
                var toggle = new MenuItem
                {
                    Header = App.Text("RemoteCM.EnableAutoFetch"),
                    Icon = owner.CreateMenuIcon("Icons.AutoFetch"),
                    Tag = target.DisableAutoFetch ? "OFF" : "ON",
                    IsEnabled = remote.CanSync,
                };
                toggle.Click += async (_, e) =>
                {
                    if (remote.Workspace == repo && repo.CanManageLayout())
                        await repo.ToggleAutoFetchOnRemoteAsync(target);
                    e.Handled = true;
                };
                menu.Items.Add(toggle);
            }

            menu.Items.Add(new Separator());
            SyncPopup(menu, repo, App.Text("RemoteCM.Edit"), "Icons.Edit",
                () => new ViewModels.EditRemote(repo, target), writable);
            SyncPopup(menu, repo, App.Text("RemoteCM.SetPushURL"), "Icons.Link",
                () => new ViewModels.SetPushURL(repo, target), writable);
            SyncPopup(menu, repo, App.Text("RemoteCM.Delete"), "Icons.Clear",
                () => new ViewModels.DeleteRemote(repo, target), writable);
            menu.Items.Add(new Separator());
            Add(menu, App.Text("RemoteCM.CopyURL"), () => _ = owner.CopyTextAsync(target.URL),
                Contracts.RemoteInfo.IsSupportedUrl(target.URL));
            menu.Open(owner);
        }

        private static void Publish(ContextMenu menu, ViewModels.Repository repo, string fullName, string sha)
        {
            var branch = repo.Branches.Find(b => b.FullName == fullName);
            if (branch == null)
            {
                var tag = repo.Tags.Find(t => $"refs/tags/{t.Name}" == fullName && t.SHA == sha);
                if (tag != null)
                {
                    Add(menu, App.Text("BranchCM.CompareWith"), () => new ViewModels.CompareCommandPalette(repo, tag).Open());
                    SyncPopup(menu, repo, App.Text("TagCM.Push", tag.Name), "Icons.Push",
                        () => new ViewModels.PushTag(repo, tag), repo.CanSync);
                }
                return;
            }

            Add(menu, App.Text("BranchCM.CompareWith"), () => new ViewModels.CompareCommandPalette(repo, branch).Open());
            if (!branch.IsLocal)
            {
                if (repo.CurrentBranch is { IsDetachedHead: false } current)
                    SyncPopup(menu, repo, App.Text("BranchCM.PullInto", branch.FriendlyName, current.Name), "Icons.Pull",
                        () => new ViewModels.Pull(repo, branch), repo.CanSync);
                return;
            }

            if (branch.IsDetachedHead)
                return;
            SyncPopup(menu, repo, App.Text("BranchCM.Push", branch.Name), "Icons.Push",
                () => new ViewModels.Push(repo, branch), repo.CanSync);
            if (branch.IsCurrent)
                SyncPopup(menu, repo, App.Text("BranchCM.Pull", branch.Name), "Icons.Pull",
                    () => new ViewModels.Pull(repo, null), repo.CanSync);
            else if (!branch.HasWorktree && repo.Branches.Find(b => !b.IsLocal && b.FullName == branch.Upstream) is { } upstream)
                SyncPopup(menu, repo, App.Text("BranchCM.FetchInto", upstream.FriendlyName, branch.Name), "Icons.Fetch",
                    () => new ViewModels.FetchInto(repo, branch, upstream), repo.CanSync && branch.AheadCount == 0);
        }

        internal static void CompareRestore(ContextMenu menu, ViewModels.Repository repo, List<Models.Change> changes,
            string left, string right, string leftName, string rightName)
        {
            if (!repo.Remote.CanWrite || repo.Remote.State != "ready" || changes.Count == 0 ||
                string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
                return;
            Add(menu, App.Text("ChangeCM.ResetFileTo", leftName),
                () => _ = repo.RestoreComparisonAsync(changes, left, right, true));
            Add(menu, App.Text("ChangeCM.ResetFileTo", rightName),
                () => _ = repo.RestoreComparisonAsync(changes, left, right, false));
        }

        private static void PublishCommit(ContextMenu menu, ViewModels.Repository repo, string sha)
        {
            var current = repo.CurrentBranch;
            if (current == null || !current.Ahead.Contains(sha))
                return;

            var upstream = repo.Branches.Find(b => !b.IsLocal && b.FullName == current.Upstream);
            var commit = repo.Histories.SelectedCommits.Find(c => c.SHA == sha) ??
                repo.Histories.Commits.Find(c => c.SHA == sha);
            if (upstream != null && commit != null)
                SyncPopup(menu, repo, App.Text("CommitCM.PushRevision", sha[..10], upstream.FriendlyName), "Icons.Push",
                    () => new ViewModels.PushRevision(repo, commit, upstream), repo.CanSync);
        }
    }
}
