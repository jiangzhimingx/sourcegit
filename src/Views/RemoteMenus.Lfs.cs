using System;
using System.IO;
using System.Linq;

using Avalonia.Controls;

namespace SourceGit.Views
{
    internal static partial class RemoteMenus
    {
        internal static void Lfs(Control owner, ViewModels.Repository repo)
        {
            var remote = repo.Remote;
            _ = remote.ReadAsync(async () =>
            {
                var status = (await remote.CallAsync("lfs.status", new())).Lfs;
                if (remote.Workspace != repo || TopLevel.GetTopLevel(owner) == null)
                    return;

                var menu = new ContextMenu { Placement = PlacementMode.BottomEdgeAlignedLeft };
                var writable = remote.CanWrite && remote.State == "ready";
                if (status.Version == null)
                    menu.Items.Add(new MenuItem { Header = App.Text("GitLFS.Unavailable"), IsEnabled = false });
                else if (!status.Installed)
                    Add(menu, App.Text("GitLFS.Install"), () =>
                    {
                        if (remote.Workspace == repo)
                            remote.Write(new() { Action = "lfs-install" });
                    }, writable);
                else
                {
                    void Popup(string text, string icon, Func<ViewModels.Popup> create, bool enabled, bool start)
                    {
                        var item = new MenuItem { Header = App.Text(text), Icon = owner.CreateMenuIcon(icon), IsEnabled = enabled };
                        item.Click += async (_, e) =>
                        {
                            e.Handled = true;
                            if (remote.Workspace != repo || !repo.CanManageLayout())
                                return;
                            if (start)
                                await repo.ShowAndStartPopupAsync(create());
                            else
                                repo.ShowPopup(create());
                        };
                        menu.Items.Add(item);
                    }

                    Popup("GitLFS.AddTrackPattern", "Icons.File.Add", () => new ViewModels.LFSTrackCustomPattern(repo), writable, false);
                    menu.Items.Add(UntrackPatterns(owner, repo, status.Patterns, writable));
                    menu.Items.Add(new Separator());
                    Popup("GitLFS.Fetch", "Icons.Fetch", () => new ViewModels.LFSFetch(repo), remote.CanSync, repo.Remotes.Count == 1);
                    Popup("GitLFS.Pull", "Icons.Pull", () => new ViewModels.LFSPull(repo), remote.CanSync, repo.Remotes.Count == 1);
                    Popup("GitLFS.Push", "Icons.Push", () => new ViewModels.LFSPush(repo), remote.CanSync, repo.Remotes.Count == 1);
                    menu.Items.Add(new Separator());
                    Popup("GitLFS.Prune", "Icons.Clean", () => new ViewModels.LFSPrune(repo), writable, true);
                    menu.Items.Add(LfsRemotes(owner, repo, "GitLFS.Locks", "Icons.Lock", async name =>
                    {
                        if (repo.CanManageLayout())
                            await owner.ShowDialogAsync(new ViewModels.LFSLocks(repo, name));
                    }));
                }
                menu.Open(owner);
            });
        }

        internal static void LfsFile(ContextMenu menu, ViewModels.Repository repo, Models.Change change)
        {
            var remote = repo.Remote;
            var path = change.Path;
            if (!remote.CanWrite || remote.State != "ready" || path.EndsWith('/') || repo.Submodules.Exists(m => m.Path == path))
                return;

            var lfs = new MenuItem { Header = App.Text("GitLFS"), Icon = menu.CreateMenuIcon("Icons.LFS"), IsEnabled = false };
            menu.Items.Add(lfs);
            _ = remote.ReadAsync(async () =>
            {
                var status = (await remote.CallAsync("lfs.status", new() { Path = path })).Lfs;
                if (remote.Workspace != repo || !status.Installed)
                    return;

                var extension = Path.GetExtension(path);
                if (!status.Filtered)
                {
                    void Track(string title, string pattern, bool filename)
                    {
                        var item = new MenuItem { Header = title };
                        item.Click += (_, e) =>
                        {
                            e.Handled = true;
                            if (remote.Workspace == repo)
                                remote.Write(new() { Action = "lfs-track", LfsPattern = pattern, LfsFilename = filename });
                        };
                        lfs.Items.Add(item);
                    }
                    Track(App.Text("GitLFS.Track", path), path, true);
                    if (!string.IsNullOrEmpty(extension))
                        Track(App.Text("GitLFS.TrackByExtension", extension), "*" + extension, false);
                }
                else
                {
                    var escaped = path.Replace("*", "\\*").Replace("?", "\\?").Replace("[", "\\[").Replace("]", "\\]");
                    var patterns = status.Patterns.Where(x => x == path || x == escaped ||
                        x == Path.GetFileName(path) || x == "*" + extension).ToArray();
                    if (patterns.Length > 0)
                        lfs.Items.Add(UntrackPatterns(menu, repo, patterns, true));
                }

                if (lfs.Items.Count > 0)
                    lfs.Items.Add(new Separator());
                lfs.Items.Add(LfsRemotes(menu, repo, "GitLFS.Locks.Lock", "Icons.Lock", name =>
                    remote.Write(new() { Action = "lfs-lock", Target = name, Path = path })));
                lfs.Items.Add(LfsRemotes(menu, repo, "GitLFS.Locks.Unlock", "Icons.Unlock", name =>
                    remote.Write(new() { Action = "lfs-unlock", Target = name, Path = path })));
                lfs.IsEnabled = true;
            });
        }

        private static MenuItem UntrackPatterns(Control owner, ViewModels.Repository repo, string[] patterns, bool writable)
        {
            var remove = new MenuItem
            {
                Header = App.Text("GitLFS.UntrackPattern"),
                Icon = owner.CreateMenuIcon("Icons.File.Remove"),
                IsEnabled = writable && patterns.Length > 0,
            };
            foreach (var pattern in patterns)
            {
                var item = new MenuItem { Header = pattern };
                item.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (repo.Remote.Workspace == repo)
                        repo.Remote.Write(new() { Action = "lfs-untrack", LfsPattern = pattern });
                };
                remove.Items.Add(item);
            }
            return remove;
        }

        private static MenuItem LfsRemotes(Control owner, ViewModels.Repository repo, string text, string icon, Action<string> run)
        {
            var parent = new MenuItem { Header = App.Text(text), Icon = owner.CreateMenuIcon(icon), IsEnabled = repo.CanSync };
            foreach (var remote in repo.Remotes)
            {
                var item = repo.Remotes.Count == 1 ? parent : new MenuItem { Header = remote.Name };
                item.Click += (_, e) =>
                {
                    e.Handled = true;
                    if (repo.Remote.Workspace == repo && repo.CanSync)
                        run(remote.Name);
                };
                if (item != parent)
                    parent.Items.Add(item);
            }
            return parent;
        }
    }
}
