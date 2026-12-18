using System.Collections.Generic;
using System.Linq;

using Avalonia.Controls;

namespace SourceGit.Views
{
    internal static partial class RemoteMenus
    {
        private static void Conflicts(ContextMenu menu, Control owner, ViewModels.RemoteRepository remote, List<Models.Change> changes)
        {
            if (changes.Count == 0 || changes.Exists(c => !c.IsConflicted))
                return;

            var detail = remote.Workspace.WorkingCopy.DetailContext as ViewModels.Conflict;
            if (changes.Count == 1 && detail != null && detail.Matches(changes[0].Path))
            {
                var theirs = detail.Theirs is Models.Commit source && remote.State != "revert"
                    ? App.Text("FileCM.ResolveUsing", source.GetFriendlyName())
                    : App.Text("FileCM.UseTheirs");
                var mine = remote.Workspace.CurrentBranch?.Name;
                Add(menu, theirs, () => _ = detail.UseTheirsAsync(), remote.CanWrite);
                Add(menu, string.IsNullOrEmpty(mine) ? App.Text("FileCM.UseMine") : App.Text("FileCM.ResolveUsing", mine),
                    () => _ = detail.UseMineAsync(), remote.CanWrite);
                if (detail.CanOpenRemoteEditor)
                    Add(menu, App.Text("ChangeCM.Merge"), () => owner.ShowWindow(detail.CreateOpenMergeEditorRequest()));
                return;
            }

            var paths = changes.Select(c => c.Path).ToArray();
            Add(menu, App.Text("FileCM.UseTheirs"), () => remote.Write(new() { Action = "conflict-theirs", Paths = paths }), remote.CanWrite);
            Add(menu, App.Text("FileCM.UseMine"), () => remote.Write(new() { Action = "conflict-ours", Paths = paths }), remote.CanWrite);
        }
    }
}
