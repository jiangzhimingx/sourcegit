using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class Conflict : ObservableObject
    {
        public bool IsLocal => _repo.IsLocal;
        public bool CanChoose => _repo.CanEdit && (IsLocal || _preview != null);
        public bool CanStage => !IsLocal && CanChoose && _preview.State is not ("text" or "malformed");
        public bool CanOpenLocalEditor => IsLocal && State == Models.ConflictFileState.UnmergedText;
        public bool CanOpenRemoteEditor => !IsLocal && State == Models.ConflictFileState.UnmergedText;

        public string Marker
        {
            get => _change.ConflictMarker;
        }

        public string Description
        {
            get => _change.ConflictDesc;
        }

        public Models.ConflictFileState State
        {
            get => _state;
            private set
            {
                if (SetProperty(ref _state, value))
                {
                    OnPropertyChanged(nameof(CanOpenLocalEditor));
                    OnPropertyChanged(nameof(CanOpenRemoteEditor));
                }
            }
        }

        public object Theirs
        {
            get => _theirs;
            private set => SetProperty(ref _theirs, value);
        }

        public object Mine
        {
            get => _mine;
            private set => SetProperty(ref _mine, value);
        }

        public Conflict(Repository repo, WorkingCopy wc, Models.Change change)
        {
            _repo = repo;
            _wc = wc;
            _change = change;

            if (repo.Remote is { } remote)
            {
                _loading = remote.ReadAsync(async () =>
                {
                    _preview = await remote.CallAsync("conflict.open", new() { Path = change.Path });
                    Mine = ToCommit(_preview.Conflict.Mine) ?? (object)"HEAD";
                    Theirs = ToCommit(_preview.Conflict.Theirs) ?? (object)(remote.State == "am" ? "Patch" : "Stash or Patch");
                    State = _preview.State switch
                    {
                        "text" => Models.ConflictFileState.UnmergedText,
                        "binary" => Models.ConflictFileState.UnmergedBinary,
                        "resolved" => Models.ConflictFileState.Resolved,
                        _ => Models.ConflictFileState.Unknown,
                    };
                    OnPropertyChanged(nameof(CanChoose));
                    OnPropertyChanged(nameof(CanStage));
                });
                return;
            }

            Task.Run(async () =>
            {
                _head = new Commands.QuerySingleCommit(repo.FullPath, "HEAD").GetResult();

                var (mine, theirs) = wc.InProgressContext switch
                {
                    CherryPickInProgress cherryPick => (_head, cherryPick.Head),
                    RebaseInProgress rebase => (rebase.Onto, rebase.StoppedAt),
                    AmInProgress applying => (_head, (object)"Patch"),
                    RevertInProgress revert => (_head, revert.Head),
                    MergeInProgress merge => (_head, merge.Source),
                    _ => (_head, (object)"Stash or Patch"),
                };

                var state = Models.ConflictFileState.Unknown;
                if ((_change.ConflictReason is Models.ConflictReason.BothAdded or Models.ConflictReason.BothModified) && !Directory.Exists(Path.Combine(_repo.FullPath, _change.Path)))
                    state = await new Commands.QueryConflictFileState(repo.FullPath, change)
                        .GetResultAsync()
                        .ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    State = state;
                    Mine = mine;
                    Theirs = theirs;
                });
            });
        }

        internal static Models.ConflictReason GetReason(Contracts.Change change)
        {
            if (!change.IsUnmerged)
                return Models.ConflictReason.None;
            return (change.Index + change.Worktree) switch
            {
                "DD" => Models.ConflictReason.BothDeleted,
                "AU" => Models.ConflictReason.AddedByUs,
                "UD" => Models.ConflictReason.DeletedByThem,
                "UA" => Models.ConflictReason.AddedByThem,
                "DU" => Models.ConflictReason.DeletedByUs,
                "AA" => Models.ConflictReason.BothAdded,
                "UU" => Models.ConflictReason.BothModified,
                _ => Models.ConflictReason.None,
            };
        }

        internal static Models.Commit ToCommit(Contracts.ConflictSide side)
        {
            if (side == null)
                return null;
            var author = Models.User.FindOrAdd($"{side.Author}±{side.Email}");
            var commit = new Models.Commit
            {
                SHA = side.Oid,
                Subject = side.Subject,
                Author = author,
                Committer = author,
                AuthorTime = side.Time,
                CommitterTime = side.Time,
            };
            commit.ParseDecorators(side.Refs);
            return commit;
        }

        internal bool Matches(string path) => _change.Path == path;

        private async Task ResolveRemoteAsync(string action)
        {
            await _loading;
            if (_preview != null && _repo.Remote.Workspace == _repo)
                await _repo.Remote.WriteAsync(new() { Action = action, Path = _change.Path, Expected = _preview.Fingerprint });
        }

        internal Task StageAsync() => ResolveRemoteAsync("conflict-stage");

        public Task UseTheirsAsync() => IsLocal ? _wc.UseTheirsAsync([_change]) : ResolveRemoteAsync("conflict-theirs");

        public Task UseMineAsync() => IsLocal ? _wc.UseMineAsync([_change]) : ResolveRemoteAsync("conflict-ours");

        public MergeConflictEditor CreateOpenMergeEditorRequest()
        {
            if (CanOpenRemoteEditor)
                return new MergeConflictEditor(_repo, _change.Path, _preview, Mine, Theirs);
            return CanOpenLocalEditor ? new MergeConflictEditor(_repo, _head, _change.Path) : null;
        }

        public async Task MergeExternalAsync()
        {
            if (CanOpenLocalEditor)
                await _wc.UseExternalMergeToolAsync(_change);
        }

        private readonly Task _loading;
        private Contracts.Reply _preview;
        private Repository _repo = null;
        private WorkingCopy _wc = null;
        private Models.Change _change = null;
        private Models.Commit _head = null;
        private Models.ConflictFileState _state = Models.ConflictFileState.Unknown;
        private object _mine = null;
        private object _theirs = null;
    }
}
