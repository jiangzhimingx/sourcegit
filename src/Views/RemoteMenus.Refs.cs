using System;
using System.Collections.Generic;
using System.Linq;

using Avalonia.Controls;

namespace SourceGit.Views
{
    internal static partial class RemoteMenus
    {
        private static void RefDialog(ContextMenu menu, ViewModels.Repository repo, string label, string icon,
            Func<ViewModels.Popup> create, bool enabled = true)
        {
            SyncPopup(menu, repo, label, icon, create, enabled && repo.Remote.CanWrite && repo.Remote.State == "ready");
        }

        private static void Refs(ContextMenu menu, Control owner, ViewModels.Repository repo, string name,
            string fullName, string sha, bool checkout)
        {
            var remote = repo.Remote;
            var current = repo.CurrentBranch;
            var branch = repo.Branches.Find(b => b.FullName == fullName);
            if (branch == null)
            {
                var tag = repo.Tags.Find(t => "refs/tags/" + t.Name == fullName);
                if (tag == null)
                    return;
                RefDialog(menu, repo, App.Text("CreateBranch"), "Icons.Branch.Add", () => new ViewModels.CreateBranch(repo, tag));
                RefDialog(menu, repo, App.Text("TagCM.Checkout"), "Icons.Detached", () => new ViewModels.CheckoutDetached(repo, tag));
                if (current != null && current.Head != sha)
                {
                    RefDialog(menu, repo, App.Text("TagCM.Merge", name, current.Name), "Icons.Merge",
                        () => new ViewModels.Merge(repo, tag, current.Name));
                    Add(menu, App.Text("TagCM.CompareWithHead"), () => owner.ShowWindow(new ViewModels.Compare(repo, tag, current)));
                }
                RefDialog(menu, repo, App.Text("TagCM.Delete", tag.Name), "Icons.Clear", () => new ViewModels.DeleteTag(repo, tag));
                Add(menu, App.Text("TagCM.Copy.Name"), () => _ = owner.CopyTextAsync(tag.Name));
                if (!string.IsNullOrEmpty(tag.Message))
                    Add(menu, App.Text("TagCM.Copy.Message"), () => _ = owner.CopyTextAsync(tag.Message));
                if (tag.Creator is { Email.Length: > 0 })
                    Add(menu, App.Text("TagCM.Copy.Tagger"), () => _ = owner.CopyTextAsync(tag.Creator.ToString()));
                return;
            }

            var writable = remote.CanWrite && remote.State == "ready";
            if ((checkout || !branch.IsLocal) && !branch.IsCurrent)
                Add(menu, App.Text(branch.HasWorktree ? "BranchCM.SwitchToWorktree" : "BranchCM.Checkout", name),
                    () => _ = repo.CheckoutBranchAsync(branch), branch.HasWorktree || writable);

            var upstream = repo.Branches.Find(b => b.FullName == branch.Upstream);
            if (upstream != null)
            {
                if (!branch.HasWorktree && branch.AheadCount == 0 && branch.BehindCount > 0)
                {
                    RefDialog(menu, repo, App.Text("BranchCM.FastForward", upstream.FriendlyName), "Icons.FastForward", () =>
                        branch.IsCurrent ? new ViewModels.Merge(repo, upstream, branch.Name, true) :
                            new ViewModels.ResetWithoutCheckout(repo, branch, upstream));
                }
                Add(menu, App.Text("BranchCM.CompareWithSpecial", upstream.FriendlyName),
                    () => owner.ShowWindow(new ViewModels.Compare(repo, upstream, branch)));
            }
            if (current != null && current.Head != sha)
            {
                RefDialog(menu, repo, App.Text("BranchCM.Merge", name, current.Name), "Icons.Merge",
                    () => new ViewModels.Merge(repo, branch, current.Name, false));
                RefDialog(menu, repo, App.Text("BranchCM.Rebase", current.Name, name), "Icons.Rebase",
                    () => new ViewModels.Rebase(repo, current, branch));
                if (!current.IsDetachedHead)
                {
                    Add(menu, App.Text("BranchCM.InteractiveRebase.Manually", current.Name, name),
                        () => _ = remote.ReadAsync(async () =>
                        {
                            var commit = await remote.GetCommitAsync(sha);
                            if (commit != null && remote.Workspace == repo && repo.CanManageLayout())
                                await owner.ShowDialogAsync(new ViewModels.InteractiveRebase(repo, commit));
                        }), writable);
                }
                Add(menu, App.Text("BranchCM.CompareWithHead"), () => owner.ShowWindow(new ViewModels.Compare(repo, branch, current)));
            }
            if (branch.IsLocal && !branch.IsCurrent && !branch.HasWorktree &&
                repo.GetSelectedCommitInHistory() is { } selected && selected.SHA != sha)
            {
                RefDialog(menu, repo, App.Text("BranchCM.ResetToSelectedCommit", name, selected.SHA[..10]), "Icons.Reset",
                    () => new ViewModels.ResetWithoutCheckout(repo, branch, selected));
            }

            RefDialog(menu, repo, App.Text("CreateBranch"), "Icons.Branch.Add", () => new ViewModels.CreateBranch(repo, branch));
            RefDialog(menu, repo, App.Text("CreateTag"), "Icons.Tag.Add", () => new ViewModels.CreateTag(repo, branch));
            if (!branch.IsDetachedHead)
            {
                menu.Items.Add(new Separator());
                if (branch.IsLocal)
                {
                    Add(menu, App.Text(repo.IsBranchPinned(branch) ? "BranchCM.Unpin" : "BranchCM.Pin", name),
                        () => repo.TogglePinBranch(branch));
                    var candidates = repo.Branches.FindAll(b => !b.IsLocal);
                    RefDialog(menu, repo, App.Text("BranchCM.Tracking"), "Icons.Track",
                        () => new ViewModels.SetUpstream(repo, branch, candidates),
                        candidates.Count > 0 || !string.IsNullOrEmpty(branch.Upstream));
                    RefDialog(menu, repo, App.Text("BranchCM.Rename", name), "Icons.Rename", () => new ViewModels.RenameBranch(repo, branch));
                }
                Add(menu, App.Text("BranchCM.EditDescription", name), () => _ = remote.ReadAsync(async () =>
                {
                    var result = await remote.CallAsync("ref.description", new() { SourceRef = fullName, Right = sha });
                    if (remote.Workspace == repo && repo.CanManageLayout())
                        repo.ShowPopup(new ViewModels.EditBranchDescription(repo, branch, result.Text));
                }), writable);
                RefDialog(menu, repo, App.Text("BranchCM.Delete", name), "Icons.Clear", () => new ViewModels.DeleteBranch(repo, branch),
                    !branch.IsCurrent && (branch.IsLocal || remote.CanSync));
            }
            Add(menu, App.Text("BranchCM.CopyName"), () => _ = owner.CopyTextAsync(branch.Name));
        }

        private static void Revisions(ContextMenu menu, Control owner, ViewModels.Repository repo, List<Models.Commit> commits)
        {
            if (commits.Count == 1)
            {
                var commit = commits[0];
                var label = commit.GetFriendlyName();
                RefDialog(menu, repo, App.Text("CreateBranch"), "Icons.Branch.Add", () => new ViewModels.CreateBranch(repo, commit));
                RefDialog(menu, repo, App.Text("CreateTag"), "Icons.Tag.Add", () => new ViewModels.CreateTag(repo, commit));
                if (repo.CurrentBranch is { } current && current.Head != commit.SHA)
                {
                    RefDialog(menu, repo, App.Text("CommitCM.Checkout"), "Icons.Detached", () => new ViewModels.CheckoutDetached(repo, commit));
                    RefDialog(menu, repo, App.Text("CommitCM.Reset", current.Name, label), "Icons.Reset",
                        () => new ViewModels.Reset(repo, current, commit));
                    RefDialog(menu, repo, App.Text("CommitCM.Rebase", current.Name, label), "Icons.Rebase",
                        () => new ViewModels.Rebase(repo, current, commit));
                    RefDialog(menu, repo, App.Text("BranchCM.Merge", label, current.Name), "Icons.Merge",
                        () => new ViewModels.Merge(repo, commit, current.Name));
                }
                Add(menu, App.Text("CommitCM.CherryPick"), () => _ = repo.Histories.CherryPickAsync(commit),
                    repo.Remote.CanWrite && repo.Remote.State == "ready");
                RefDialog(menu, repo, App.Text("CommitCM.Revert"), "Icons.Undo", () => new ViewModels.Revert(repo, commit));
                menu.Items.Add(new Separator());
                Add(menu, App.Text("CommitCM.CopyCommitMessage"), () => _ = repo.Remote.ReadAsync(async () =>
                    await owner.CopyTextAsync(await repo.Histories.GetCommitFullMessageAsync(commit))));
            }
            else if (commits.Count > 1)
            {
                RefDialog(menu, repo, App.Text("CommitCM.CherryPickMultiple"), "Icons.CherryPick", () => new ViewModels.CherryPick(repo, commits),
                    commits.All(c => c.Parents.Count <= 1));
                RefDialog(menu, repo, App.Text("CommitCM.MergeMultiple"), "Icons.Merge", () => new ViewModels.MergeMultiple(repo, commits),
                    commits.All(c => !c.IsCurrentHead));
                menu.Items.Add(new Separator());
            }
        }

        private static void StashOptions(ContextMenu menu, ViewModels.RemoteRepository remote, Models.Stash stash, Control owner)
        {
            var repo = remote.Workspace;
            RefDialog(menu, repo, App.Text("StashCM.Apply"), "Icons.CheckCircled", () => new ViewModels.ApplyStash(repo, stash));
            RefDialog(menu, repo, "git stash pop", "Icons.CheckCircled", () => new ViewModels.ApplyStash(repo, stash) { DropAfterApply = true });
            RefDialog(menu, repo, App.Text("StashCM.Branch"), "Icons.Branch.Add", () => new ViewModels.CheckoutBranchFromStash(repo, stash));
            RefDialog(menu, repo, App.Text("StashCM.Drop"), "Icons.Clear", () => new ViewModels.DropStash(repo, stash));
            menu.Items.Add(new Separator());
            menu.Items.Add(StashesPage.CreatePatchItem(owner, repo.StashesPage, stash));
        }
    }
}
