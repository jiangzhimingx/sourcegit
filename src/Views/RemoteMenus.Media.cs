using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

using Avalonia.Controls;
using Avalonia.Platform.Storage;

using SourceGit.ViewModels;

namespace SourceGit.Views
{
    internal static partial class RemoteMenus
    {
        private static void Media(ContextMenu menu, Control owner, ViewModels.Repository repo,
            List<Models.Change> changes, string revision, bool staged, string left)
        {
            if (changes.Count == 1 && !repo.Submodules.Exists(m => m.Path == changes[0].Path))
            {
                var change = changes[0];
                var worktree = string.IsNullOrEmpty(revision);
                var path = change.Path;
                var deleted = (revision == null && !staged ? change.WorkTree : change.Index) == Models.ChangeState.Deleted;
                var blamePath = worktree && !string.IsNullOrEmpty(change.OriginalPath) ? change.OriginalPath : path;
                var blameRevision = worktree ? repo.CurrentBranch?.Head : deleted ? left : revision;
                if (!string.IsNullOrEmpty(blameRevision) &&
                    !(worktree && (change.Index == Models.ChangeState.Added || change.WorkTree == Models.ChangeState.Untracked)))
                    Add(menu, App.Text("Blame"), () => owner.ShowWindow(new ViewModels.Blame(repo, blamePath, blameRevision)));

                if (!deleted && !change.IsConflicted)
                {
                    Add(menu, App.Text("OpenFile"), () => OpenFile(owner, repo.Remote, path, worktree ? null : revision, staged));
                    Add(menu, App.Text("SaveAs"), () => SaveRemoteFile(owner, repo, path, worktree ? null : revision, staged));
                }
            }

            if (left is { Length: >= 10 } && revision is { Length: >= 10 })
                CompareRestore(menu, repo, changes, left, revision, left[..10], revision[..10]);
            else if (changes.Count == 1 && repo.Remote.CanWrite && revision != null)
            {
                var change = changes[0];
                void Restore(string oid, string path)
                {
                    Add(menu, App.Text("ChangeCM.ResetFileTo", oid[..10]), () =>
                    {
                        if (repo.Remote.Workspace == repo)
                            repo.Remote.Write(new() { Action = "restore-revision", Path = path, Right = oid });
                    });
                }
                if (!string.IsNullOrEmpty(left) && change.Index != Models.ChangeState.Added)
                    Restore(left, string.IsNullOrEmpty(change.OriginalPath) ? change.Path : change.OriginalPath);
                if (revision.Length != 0 && change.Index != Models.ChangeState.Deleted)
                    Restore(revision, change.Path);
            }

            if (changes.Count > 0 && revision != null && (left != null || changes[0].Index != Models.ChangeState.None))
            {
                Add(menu, App.Text("FileCM.SaveAsPatch"), () => _ = repo.Remote.ReadAsync(async () =>
                {
                    var destination = await ChoosePatchDestinationAsync(owner);
                    if (destination != null && await RemoteMedia.SavePatchAsync(repo, changes, left, revision, destination))
                        repo.SendNotification(App.Text("SaveAsPatchSuccess"));
                }));
            }
        }

        internal static void OpenFile(Control owner, ViewModels.RemoteRepository remote, string path, string revision = null, bool staged = false)
        {
            if (TopLevel.GetTopLevel(owner) is not Window window)
                return;
            _ = remote.ReadAsync(async () =>
            {
                var content = await RemoteMedia.RevisionAsync(remote, path, revision, staged);
                var viewer = new Window
                {
                    Title = path,
                    Width = 880,
                    Height = 620,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = new RevisionFileContentViewer { Content = content },
                };
                viewer.Show(window);
            });
        }

        internal static void SaveRemoteFile(Control owner, ViewModels.Repository repo, string path, string revision, bool staged = false)
        {
            var storage = TopLevel.GetTopLevel(owner)?.StorageProvider;
            if (storage == null)
                return;
            _ = repo.Remote.ReadAsync(async () =>
            {
                var name = Path.GetFileName(path);
                var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = App.Text("SaveAs"),
                    SuggestedFileName = name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 ? name : null,
                });
                if (file?.TryGetLocalPath() is { } destination)
                    await RemoteMedia.SaveAsync(repo, new() { Path = path, Right = revision, Staged = staged }, destination);
            });
        }

        internal static async Task<string> ChoosePatchDestinationAsync(Control owner)
        {
            var storage = TopLevel.GetTopLevel(owner)?.StorageProvider;
            if (storage == null)
                return null;
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = App.Text("FileCM.SaveAsPatch"),
                DefaultExtension = ".patch",
                FileTypeChoices = [new FilePickerFileType("Patch File") { Patterns = ["*.patch"] }],
            });
            return file?.TryGetLocalPath();
        }
    }
}
