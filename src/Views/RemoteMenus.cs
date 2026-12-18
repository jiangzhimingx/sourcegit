using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Controls;

namespace SourceGit.Views
{
    // Keep local filesystem and process actions out of SSH context menus.
    internal static class RemoteMenus
    {
        private static void Add(ContextMenu menu, string title, Action action, bool enabled = true)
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
                Add(menu, App.Text("CommitCM.CherryPick"), () => remote.RequestAction("cherry-pick", commit.SHA), remote.CanWrite);
                Add(menu, App.Text("CommitCM.Revert"), () => remote.RequestAction("revert", commit.SHA), remote.CanWrite);
                menu.Items.Add(new Separator());
            }
            else if (commits.Count > 1)
            {
                Add(menu, App.Text("RemoteSSH.CompareWith", commits[0].SHA[..10], commits[^1].SHA[..10]),
                    () => repo.Histories.Compare(commits[0], commits[^1]));
            }
            Add(menu, App.Text("CommitCM.CopySHA"), () => _ = owner.CopyTextAsync(string.Join('\n', commits.Select(x => x.SHA))));
            Add(menu, App.Text("CommitCM.CopySubject"), () => _ = owner.CopyTextAsync(string.Join('\n', commits.Select(x => x.Subject))));
            menu.Open(owner);
        }

        internal static void Reference(Control owner, ViewModels.Repository repo, string name, string fullName, string sha, bool checkout)
        {
            var menu = new ContextMenu();
            var remote = repo.Remote;
            var branch = repo.Branches.Find(x => x.FullName == fullName);
            if (checkout && branch != null)
            {
                var attached = !string.IsNullOrEmpty(branch.WorktreePath);
                Add(menu, App.Text(attached ? "BranchCM.SwitchToWorktree" : "BranchCM.Checkout", name),
                    () => _ = repo.CheckoutBranchAsync(branch), attached || remote.CanWrite);
            }
            if (branch != null && !branch.IsCurrent && string.IsNullOrEmpty(branch.WorktreePath))
            {
                Add(menu, App.Text("BranchCM.CheckoutAsWorktree", name), () =>
                {
                    if (repo.CanManageLayout())
                        repo.ShowPopup(branch.IsLocal ? new ViewModels.CheckoutAsWorktree(repo, branch) :
                            new ViewModels.CheckoutRemoteBranchAsWorktree(repo, branch));
                }, remote.CanWrite);
            }
            if (repo.CurrentBranch is { } current && current.Head != sha)
            {
                Add(menu, App.Text("BranchCM.Merge", name, current.Name), () => remote.RequestAction("merge", fullName), remote.CanWrite);
                Add(menu, App.Text("BranchCM.Rebase", current.Name, name), () => remote.RequestAction("rebase", fullName), remote.CanWrite);
            }
            Add(menu, App.Text("CommitCM.CopySHA"), () => _ = owner.CopyTextAsync(sha));
            menu.Open(owner);
        }

        internal static void Fetch(Control owner, ViewModels.RemoteRepository remote, string name)
        {
            var menu = new ContextMenu();
            Add(menu, App.Text("Fetch"), () => remote.RequestAction("fetch", name), remote.CanSync);
            menu.Open(owner);
        }

        internal static void Stash(Control owner, ViewModels.RemoteRepository remote, Models.Stash stash)
        {
            var menu = new ContextMenu();
            Add(menu, App.Text("StashCM.Apply"), () => remote.RequestAction("stash-apply", stash.Name), remote.CanWrite);
            Add(menu, "git stash pop", () => remote.RequestAction("stash-pop", stash.Name), remote.CanWrite);
            Add(menu, App.Text("StashCM.CopyMessage"), () => _ = owner.CopyTextAsync(stash.Message));
            menu.Open(owner);
        }

        internal static void Files(Control owner, List<Models.Change> changes, ViewModels.RemoteRepository remote = null, bool staged = false, ViewModels.Repository history = null, string revision = null)
        {
            var menu = new ContextMenu();
            if (remote != null)
            {
                var label = changes.Count == 1 && changes[0].IsConflicted ? "RemoteSSH.Resolve" :
                    staged ? "FileCM.Unstage" : "FileCM.Stage";
                Add(menu, App.Text(label), () => remote.StageFiles(changes, staged), remote.CanWrite);
                if (changes.Count == 1 && changes[0].WorkTree != Models.ChangeState.Untracked &&
                    changes[0].Index != Models.ChangeState.Added && remote.Workspace.WorkingCopy.DetailContext is ViewModels.DiffContext diff)
                    Add(menu, App.Text("Blame"), () => diff.LoadRemote(true));
            }
            history ??= remote?.Workspace;
            if (history != null && changes.Count == 1 && changes[0].WorkTree != Models.ChangeState.Untracked)
            {
                var path = changes[0].Path;
                Add(menu, App.Text("Submodule.Histories"), () => owner.ShowWindow(new ViewModels.FileHistories(history, path, revision)));
                if (history.Submodules.Exists(m => m.Path == path && m.Status != Models.SubmoduleStatus.NotInited))
                    Add(menu, App.Text("Submodule.Open"), () => history.OpenSubmodule(path));
            }
            Add(menu, App.Text("CopyPath"), () => _ = owner.CopyTextAsync(string.Join('\n', changes.Select(c => c.Path))));
            menu.Open(owner);
        }
    }
}
