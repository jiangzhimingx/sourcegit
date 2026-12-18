using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

using SourceGit.Contracts;

namespace SourceGit.Views
{
    internal static partial class RemoteMenus
    {
        private static void Index(ContextMenu menu, Control owner, ViewModels.RemoteRepository remote, List<Models.Change> changes, bool staged)
        {
            var repo = remote.Workspace;
            if (changes.Count == 0 || changes.Any(c => c.IsConflicted))
                return;

            string[] paths = changes.Select(x => x.Path).Distinct().ToArray();
            var writable = remote.CanWrite && remote.State == "ready";
            var single = changes.Count == 1;
            var selection = staged ? repo.WorkingCopy.SelectedStaged : repo.WorkingCopy.SelectedUnstaged;
            var folder = selection.IsSingleFolder ? selection.SingleFolderPath : null;
            var files = changes.All(c => !c.Path.EndsWith('/') && !repo.Submodules.Exists(m => m.Path == c.Path));
            void EditIndex(string action)
            {
                if (remote.Workspace == repo)
                    remote.Write(new() { Action = action, Paths = paths });
            }

            if (!staged && files)
            {
                var discard = new MenuItem
                {
                    Header = single ? App.Text("FileCM.Discard") : App.Text("FileCM.DiscardMulti", changes.Count),
                    Icon = owner.CreateMenuIcon("Icons.Undo"),
                    Tag = "Back/Delete",
                    IsEnabled = writable,
                };
                discard.Click += (_, e) =>
                {
                    repo.WorkingCopy.Discard(changes, null);
                    e.Handled = true;
                };
                menu.Items.Add(discard);
            }

            Add(menu, App.Text("FileCM.SaveAsPatch"), () => _ = remote.ReadAsync(async () =>
            {
                var destination = await ChoosePatchDestinationAsync(owner);
                if (destination != null &&
                    await ViewModels.RemoteMedia.SavePatchAsync(repo, "index.patch", new() { Paths = paths, Staged = staged, Amend = staged && repo.WorkingCopy.UseAmend }, destination))
                    repo.SendNotification(App.Text("SaveAsPatchSuccess"));
            }));
            if (staged && files && repo.CanRunRemoteActions)
            {
                foreach (var service in repo.GetPreferredOpenAIServices())
                    Add(menu, App.Text("AIAssistant.Tip") + " · " + service.Name, () =>
                    {
                        if (TopLevel.GetTopLevel(owner) is Window parent)
                            new AIAssistant { DataContext = new ViewModels.AIAssistant(repo, service, changes) }.Show(parent);
                    });
            }
            if (!files)
                return;

            if (!staged)
            {
                var untracked = changes.Find(c => c.WorkTree == Models.ChangeState.Untracked);
                if (untracked != null && (single || folder != null))
                    AddIgnoreMenu(menu, owner, repo, untracked.Path, folder, writable);
            }

            if (single && folder == null && changes[0].WorkTree != Models.ChangeState.Deleted)
                Add(menu, App.Text("RemoteSSH.RenameFile"), () => _ = RenameFileAsync(owner, remote, paths[0]), writable);

            if (changes.Exists(c => c.WorkTree == Models.ChangeState.Untracked || c.Index == Models.ChangeState.Deleted))
                return;

            if (!staged)
                Add(menu, App.Text("FileCM.AssumeUnchanged"), () => EditIndex("index-assume"), writable);
            Add(menu, App.Text("RemoteSSH.Untrack"), () => EditIndex("index-untrack"), writable);
            var mode = new MenuItem { Header = App.Text("FileModeChange").TrimEnd(' ', ':'), IsEnabled = writable };
            foreach (var executable in new[] { false, true })
            {
                var item = new MenuItem { Header = App.Text(executable ? "FileModeChange.Executable" : "FileModeChange.Normal") };
                item.Click += (_, e) =>
                {
                    EditIndex(executable ? "index-executable" : "index-normal");
                    e.Handled = true;
                };
                mode.Items.Add(item);
            }
            menu.Items.Add(mode);
        }

        private static void AddIgnoreMenu(ContextMenu menu, Control owner, ViewModels.Repository repo, string path, string folder, bool writable)
        {
            const string key = "WorkingCopy.AddToGitIgnore";
            var options = new MenuItem { Header = App.Text(key), Icon = owner.CreateMenuIcon("Icons.GitIgnore"), IsEnabled = writable };
            static string Escape(string value) => value.Replace("\\", "\\\\").Replace("*", "\\*").Replace("?", "\\?")
                .Replace("[", "\\[").Replace("]", "\\]").Replace(" ", "\\ ");

            void Option(string label, string rule, string storage = null, string relative = null)
            {
                var item = new MenuItem { Header = label };
                item.Click += (_, e) =>
                {
                    if (repo.CanManageLayout())
                        repo.ShowPopup(new ViewModels.AddToIgnore(repo, path, rule, storage, relative));
                    e.Handled = true;
                };
                options.Items.Add(item);
            }

            if (!string.IsNullOrEmpty(folder))
            {
                Option(App.Text(key + ".InFolder"), "/" + Escape(folder.TrimEnd('/')) + "/");
            }
            else
            {
                var slash = path.LastIndexOf('/');
                var dir = slash < 0 ? null : path[..slash];
                var name = path[(slash + 1)..];
                Option(App.Text(key + ".SingleFile"), "/" + Escape(path), dir, "/" + Escape(name));
                var dot = name.LastIndexOf('.');
                if (dot > 0 && dot < name.Length - 1)
                {
                    var extension = name[dot..];
                    var pattern = "*" + Escape(extension);
                    Option(App.Text(key + ".Extension", extension), pattern);
                    if (dir != null)
                        Option(App.Text(key + ".ExtensionInSameFolder", extension), "/" + Escape(dir) + "/" + pattern, dir, "/" + pattern);
                }
                if (dir != null)
                    Option(App.Text(key + ".UntrackedInSameFolder"), "/" + Escape(dir) + "/");
            }
            menu.Items.Add(options);
        }

        private static async Task RenameFileAsync(Control owner, ViewModels.RemoteRepository remote, string path)
        {
            if (TopLevel.GetTopLevel(owner) is not Window parent)
                return;
            var repo = remote.Workspace;
            var input = new TextBox { Text = path, MinWidth = 360, Height = 30 };
            var accept = new Button { Classes = { "flat", "primary" }, Content = App.Text("Sure"), MinWidth = 80, IsDefault = true };
            var cancel = new Button { Classes = { "flat" }, Content = App.Text("Cancel"), MinWidth = 80, IsCancel = true };
            var dialog = new Window
            {
                Title = App.Text("RemoteSSH.RenameFile"),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.Height,
                Width = 460,
                CanResize = false,
                Content = new StackPanel
                {
                    Margin = new Thickness(16),
                    Spacing = 10,
                    Children =
                    {
                        new TextBlock { Text = App.Text("RenameBranch.Name") },
                        input,
                        new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                            Spacing = 6, Children = { accept, cancel } },
                    },
                },
            };
            dialog.Opened += (_, _) =>
            {
                input.Focus();
                input.SelectionStart = path.LastIndexOf('/') + 1;
                input.SelectionEnd = path.Length;
            };
            accept.Click += (_, _) => dialog.Close(input.Text);
            cancel.Click += (_, _) => dialog.Close();
            var destination = await dialog.ShowDialog<string>(parent);
            if (remote.Workspace == repo && !string.IsNullOrWhiteSpace(destination) && destination != path)
                remote.Write(new Query { Action = "index-rename", Path = path, Destination = destination });
        }
    }
}
