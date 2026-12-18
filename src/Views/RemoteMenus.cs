using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Controls;

namespace SourceGit.Views
{
    // Keep local filesystem and process actions out of SSH context menus.
    internal static partial class RemoteMenus
    {
        private static void Add(ItemsControl menu, string title, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = title, IsEnabled = enabled };
            item.Click += (_, e) =>
            {
                action();
                e.Handled = true;
            };
            menu.Items.Add(item);
        }

        internal static void Commits(Control owner, ViewModels.Repository repo, List<Models.Commit> commits)
        {
            var remote = repo.Remote;
            var menu = new ContextMenu();
            if (commits.Count == 1)
            {
                var commit = commits[0];
                Add(menu, App.Text("RemoteSSH.Pin", commit.SHA[..10]), () => remote.CompareBase = commit);
                if (remote.CompareBase is { } left && left.SHA != commit.SHA)
                    Add(menu, App.Text("RemoteSSH.CompareWith", left.SHA[..10], commit.SHA[..10]), () => repo.Histories.Compare(left, commit));
                var head = repo.Histories.Commits.Find(x => x.IsCurrentHead);
                if (head != null && head.SHA != commit.SHA)
                    Add(menu, App.Text("CommitCM.CompareWithHead"), () => repo.Histories.Compare(commit, head));
                menu.Items.Add(new Separator());
                PublishCommit(menu, repo, commit.SHA);
                CommitTools(menu, owner, repo, commit);
            }
            else if (commits.Count > 1)
            {
                Add(menu, App.Text("RemoteSSH.CompareWith", commits[0].SHA[..10], commits[^1].SHA[..10]),
                    () => repo.Histories.Compare(commits[0], commits[^1]));
            }
            Add(menu, App.Text("CommitCM.SaveAsPatch"), () => _ = remote.ReadAsync(async () =>
            {
                var path = await ChoosePatchDestinationAsync(owner);
                if (path != null && await ViewModels.RemoteMedia.SavePatchAsync(repo, "tool.patch",
                    new() { Tips = commits.Select(c => c.SHA).Reverse().ToArray() }, path))
                    repo.SendNotification(App.Text("SaveAsPatchSuccess"));
            }));
            Revisions(menu, owner, repo, commits);
            Add(menu, App.Text("CommitCM.CopySHA"), () => _ = owner.CopyTextAsync(string.Join('\n', commits.Select(x => x.SHA))));
            Add(menu, App.Text("CommitCM.CopySubject"), () => _ = owner.CopyTextAsync(string.Join('\n', commits.Select(x => x.Subject))));
            menu.Open(owner);
        }

        internal static void Reference(Control owner, ViewModels.Repository repo, string name, string fullName, string sha, bool checkout)
        {
            var menu = new ContextMenu();
            var remote = repo.Remote;
            var branch = repo.Branches.Find(x => x.FullName == fullName);
            Refs(menu, owner, repo, name, fullName, sha, checkout);
            Publish(menu, repo, fullName, sha);
            Archive(menu, owner, remote, sha);
            if (branch != null)
                Custom(menu, repo, Models.CustomActionScope.Branch, branch);
            else if (repo.Tags.Find(t => t.SHA == sha && t.Name == name) is { } tag)
                Custom(menu, repo, Models.CustomActionScope.Tag, tag);
            if (branch != null && !branch.IsCurrent && string.IsNullOrEmpty(branch.WorktreePath))
            {
                Add(menu, App.Text("BranchCM.CheckoutAsWorktree", name), () =>
                {
                    if (repo.CanManageLayout())
                        repo.ShowPopup(branch.IsLocal ? new ViewModels.CheckoutAsWorktree(repo, branch) :
                            new ViewModels.CheckoutRemoteBranchAsWorktree(repo, branch));
                }, remote.CanWrite);
            }
            Add(menu, App.Text("CommitCM.CopySHA"), () => _ = owner.CopyTextAsync(sha));
            menu.Open(owner);
        }

        internal static void Fetch(Control owner, ViewModels.RemoteRepository remote, string name)
        {
            Sync(owner, remote, name);
        }

        internal static void Stash(Control owner, ViewModels.RemoteRepository remote, Models.Stash stash)
        {
            var menu = new ContextMenu();
            StashOptions(menu, remote, stash, owner);
            Add(menu, App.Text("StashCM.CopyMessage"), () => _ = owner.CopyTextAsync(stash.Message));
            menu.Open(owner);
        }

        internal static void Files(Control owner, List<Models.Change> changes, ViewModels.RemoteRepository remote = null, bool staged = false, ViewModels.Repository history = null, string revision = null, string folder = null, string left = null)
        {
            var menu = new ContextMenu();
            if (remote != null)
            {
                var label = changes.Count == 1 && changes[0].IsConflicted ? "RemoteSSH.Resolve" :
                    staged ? "FileCM.Unstage" : "FileCM.Stage";
                Add(menu, App.Text(label), () => remote.StageFiles(changes, staged), remote.CanWrite);
                Index(menu, owner, remote, changes, staged);
                Conflicts(menu, owner, remote, changes);
                Add(menu, App.Text("FileCM.Stash"), () =>
                {
                    if (remote.Workspace.CanManageLayout())
                        remote.Workspace.ShowPopup(new ViewModels.StashChanges(remote.Workspace, changes));
                }, remote.CanWrite && !remote.Workspace.WorkingCopy.UseAmend);
            }
            history ??= remote?.Workspace;
            if (history?.Remote != null && changes.Count == 1 && folder == null)
                LfsFile(menu, history, changes[0]);
            if (history != null && changes.Count == 1 && folder == null)
                Custom(menu, history, Models.CustomActionScope.File, new Models.CustomActionTargetFile(changes[0].Path,
                    string.IsNullOrEmpty(revision) ? null : new Models.Commit { SHA = revision }));
            if (history != null && folder != null)
                Add(menu, App.Text("DirHistories"), () => owner.ShowWindow(new ViewModels.DirHistories(history, folder, revision)));
            if (history != null)
                Media(menu, owner, history, changes, revision, staged, left);
            if (history != null && changes.Count == 1 && changes[0].WorkTree != Models.ChangeState.Untracked)
            {
                var path = changes[0].Path;
                Add(menu, App.Text("Submodule.Histories"), () => owner.ShowWindow(new ViewModels.FileHistories(history, path, string.IsNullOrEmpty(revision) ? null : revision)));
                if (history.Submodules.Exists(m => m.Path == path && m.Status != Models.SubmoduleStatus.NotInited))
                    Add(menu, App.Text("Submodule.Open"), () => history.OpenSubmodule(path));
            }
            if (history != null)
                Add(menu, App.Text("CopyFullPath"), () => _ = owner.CopyTextAsync(folder != null ? history.GetDisplayPath(folder) :
                    string.Join('\n', changes.Select(c => history.GetDisplayPath(c.Path)))));
            Add(menu, App.Text("CopyPath"), () => _ = owner.CopyTextAsync(string.Join('\n', changes.Select(c => c.Path))));
            menu.Open(owner);
        }
    }
}
