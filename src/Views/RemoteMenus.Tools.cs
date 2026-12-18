using System.IO;

using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace SourceGit.Views
{
    internal static partial class RemoteMenus
    {
        private static void Custom(ContextMenu menu, ViewModels.Repository repo, Models.CustomActionScope scope, object target)
        {
            foreach (var (action, _) in repo.GetCustomActions(scope))
                Add(menu, action.Name, () => _ = repo.ExecCustomActionAsync(action, target), repo.CanRunRemoteActions);
        }

        private static void Archive(ContextMenu menu, Control owner, ViewModels.RemoteRepository remote, string sha)
        {
            Add(menu, App.Text("Archive"), () => _ = remote.ReadAsync(async () =>
            {
                var storage = TopLevel.GetTopLevel(owner)?.StorageProvider;
                if (storage == null)
                    return;
                var output = await storage.SaveFilePickerAsync(new()
                {
                    Title = App.Text("Archive.Title"),
                    SuggestedFileName = $"archive-{sha[..10]}.zip",
                    DefaultExtension = ".zip",
                    FileTypeChoices = [new FilePickerFileType("ZIP") { Patterns = ["*.zip"] }],
                });
                if (output?.TryGetLocalPath() is { } path)
                {
                    var reply = await remote.CallAsync("tool.archive", new() { Right = sha });
                    await File.WriteAllBytesAsync(path, reply.Data);
                }
            }));
        }

        private static void CommitTools(ContextMenu menu, Control owner, ViewModels.Repository repo, Models.Commit commit)
        {
            var remote = repo.Remote;
            if (!repo.IsBare)
                Add(menu, App.Text("CommitCM.CompareWithWorktree"), () => repo.Histories.CompareWithWorktree(commit));
            Archive(menu, owner, remote, commit.SHA);
            Custom(menu, repo, Models.CustomActionScope.Commit, commit);
            if (remote.State == "bisect" && remote.CanWrite)
            {
                foreach (var step in new[] { "Good", "Bad", "Skip" })
                    Add(menu, App.Text("Bisect." + step), () => remote.Write(new()
                    {
                        Action = "tool-bisect-" + step.ToLowerInvariant(),
                        Right = commit.SHA,
                    }));
            }
            if (repo.IsBare || repo.CurrentBranch is not { IsDetachedHead: false } branch || !remote.CanWrite || remote.State != "ready")
                return;

            var actions = new MenuItem { Header = App.Text("CommitCM.InteractiveRebase") };
            if (branch.Head != commit.SHA)
                Add(actions, App.Text("CommitCM.InteractiveRebase.Manually", branch.Name, commit.GetFriendlyName()),
                    () => _ = owner.ShowDialogAsync(new ViewModels.InteractiveRebase(repo, commit)));
            if (commit.Parents.Count == 1)
            {
                foreach (var action in new[] { Models.InteractiveRebaseAction.Reword, Models.InteractiveRebaseAction.Edit,
                    Models.InteractiveRebaseAction.Squash, Models.InteractiveRebaseAction.Fixup, Models.InteractiveRebaseAction.Drop })
                {
                    var fold = action is Models.InteractiveRebaseAction.Squash or Models.InteractiveRebaseAction.Fixup;
                    Add(actions, App.Text("CommitCM.InteractiveRebase." + action), () => _ = remote.ReadAsync(async () =>
                    {
                        var onto = await remote.GetCommitAsync(commit.Parents[0]);
                        if (fold && onto?.Parents.Count == 1)
                            onto = await remote.GetCommitAsync(onto.Parents[0]);
                        if (onto != null)
                            await owner.ShowDialogAsync(new ViewModels.InteractiveRebase(repo, onto, new(commit.SHA, action)));
                    }));
                }
            }
            if (actions.Items.Count > 0)
                menu.Items.Add(actions);
        }
    }
}
