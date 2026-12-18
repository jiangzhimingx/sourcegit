using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class Compare : ObservableObject
    {
        internal Repository Repository => _repo;
        internal string LeftRevision => _based;
        internal string RightRevision => _to;
        internal bool IsOpen => !_closed && (_repo.IsLocal || _repo.Remote.Workspace == _repo);

        internal void Detach() => _closed = true;

        public bool IsLoadingChanges
        {
            get => _isLoadingChanges;
            private set => SetProperty(ref _isLoadingChanges, value);
        }

        public bool IsLoadingPickableCommits
        {
            get => _isLoadingPickableCommits;
            private set => SetProperty(ref _isLoadingPickableCommits, value);
        }

        public bool IsViewChanges
        {
            get => _isViewChanges;
            set => SetProperty(ref _isViewChanges, value);
        }

        public bool CanResetFiles
        {
            get => _canResetFiles;
        }

        public string BaseName
        {
            get => _baseName;
            private set => SetProperty(ref _baseName, value);
        }

        public string ToName
        {
            get => _toName;
            private set => SetProperty(ref _toName, value);
        }

        public Models.Commit BaseHead
        {
            get => _baseHead;
            private set => SetProperty(ref _baseHead, value);
        }

        public Models.Commit ToHead
        {
            get => _toHead;
            private set => SetProperty(ref _toHead, value);
        }

        public int TotalChanges
        {
            get => _totalChanges;
            private set => SetProperty(ref _totalChanges, value);
        }

        public List<Models.Change> VisibleChanges
        {
            get => _visibleChanges;
            private set => SetProperty(ref _visibleChanges, value);
        }

        public ChangeSelection ChangeSelection
        {
            get => _changeSelection;
            set
            {
                if (SetProperty(ref _changeSelection, value))
                {
                    if (value is { Count: 1, HasFolder: false })
                        DiffContext = !IsOpen ? null : _repo.IsLocal
                            ? new DiffContext(_repo.FullPath, new Models.DiffOption(_based, _to, value.Changes[0]), _diffContext)
                            : new DiffContext(_repo.Remote, value.Changes[0], _based, _to);
                    else
                        DiffContext = null;
                }
            }
        }

        public string SearchFilter
        {
            get => _searchFilter;
            set
            {
                if (SetProperty(ref _searchFilter, value))
                    RefreshVisibleChanges();
            }
        }

        public DiffContext DiffContext
        {
            get => _diffContext;
            private set => SetProperty(ref _diffContext, value);
        }

        public List<Models.Commit> LeftOnlyCommits
        {
            get => _leftOnlyCommits;
            private set => SetProperty(ref _leftOnlyCommits, value);
        }

        public List<Models.Commit> RightOnlyCommits
        {
            get => _rightOnlyCommits;
            private set => SetProperty(ref _rightOnlyCommits, value);
        }

        public Compare(Repository repo, object based, object to)
        {
            _repo = repo;
            _canResetFiles = !repo.IsBare && repo.CanEdit;
            _based = GetSHA(based);
            _to = GetSHA(to);
            _baseName = GetName(based);
            _toName = GetName(to);

            if (!repo.IsLocal)
            {
                UpdateChanges();
                _ = repo.Remote.ReadAsync(LoadRemoteCommitsAsync);
                return;
            }

            _baseHead = new Commands.QuerySingleCommit(_repo.FullPath, _based).GetResult();
            _toHead = new Commands.QuerySingleCommit(_repo.FullPath, _to).GetResult();

            UpdatePickableCommits();
            UpdateChanges();
        }

        public void NavigateTo(string commitSHA)
        {
            if (IsOpen && !string.IsNullOrEmpty(commitSHA))
                _repo.NavigateToCommit(commitSHA);
        }

        public void Swap()
        {
            if (!IsOpen)
                return;
            (_based, _to) = (_to, _based);
            (BaseName, ToName) = (_toName, _baseName);
            (BaseHead, ToHead) = (_toHead, _baseHead);
            (LeftOnlyCommits, RightOnlyCommits) = (_rightOnlyCommits, _leftOnlyCommits);
            UpdateChanges();
        }

        public void ClearSearchFilter()
        {
            SearchFilter = string.Empty;
        }

        public string GetAbsPath(string path)
        {
            return _repo.GetDisplayPath(path);
        }

        public void OpenInExternalDiffTool(Models.Change change)
        {
            if (_repo.IsLocal)
                new Commands.DiffTool(_repo.FullPath, new Models.DiffOption(_based, _to, change)).Open();
        }

        public async Task ResetToLeftAsync(Models.Change change)
        {
            if (!_repo.IsLocal)
            {
                await _repo.RestoreComparisonAsync([change], _based, _to, true);
                return;
            }
            if (!_canResetFiles)
                return;

            if (change.Index == Models.ChangeState.Added)
            {
                var fullpath = Native.OS.GetAbsPath(_repo.FullPath, change.Path);
                if (File.Exists(fullpath))
                    await new Commands.Remove(_repo.FullPath, [change.Path]).ExecAsync();
            }
            else if (change.Index == Models.ChangeState.Renamed)
            {
                var renamed = Native.OS.GetAbsPath(_repo.FullPath, change.Path);
                if (File.Exists(renamed))
                    await new Commands.Remove(_repo.FullPath, [change.Path]).ExecAsync();

                await new Commands.Checkout(_repo.FullPath).FileWithRevisionAsync(change.OriginalPath, _baseHead.SHA);
            }
            else
            {
                await new Commands.Checkout(_repo.FullPath).FileWithRevisionAsync(change.Path, _baseHead.SHA);
            }
        }

        public async Task ResetToRightAsync(Models.Change change)
        {
            if (!_repo.IsLocal)
            {
                await _repo.RestoreComparisonAsync([change], _based, _to, false);
                return;
            }
            if (change.Index == Models.ChangeState.Deleted)
            {
                var fullpath = Native.OS.GetAbsPath(_repo.FullPath, change.Path);
                if (File.Exists(fullpath))
                    await new Commands.Remove(_repo.FullPath, [change.Path]).ExecAsync();
            }
            else if (change.Index == Models.ChangeState.Renamed)
            {
                var old = Native.OS.GetAbsPath(_repo.FullPath, change.OriginalPath);
                if (File.Exists(old))
                    await new Commands.Remove(_repo.FullPath, [change.OriginalPath]).ExecAsync();

                await new Commands.Checkout(_repo.FullPath).FileWithRevisionAsync(change.Path, ToHead.SHA);
            }
            else
            {
                await new Commands.Checkout(_repo.FullPath).FileWithRevisionAsync(change.Path, ToHead.SHA);
            }
        }

        public async Task ResetMultipleToLeftAsync(List<Models.Change> changes)
        {
            if (!_repo.IsLocal)
            {
                await _repo.RestoreComparisonAsync(changes, _based, _to, true);
                return;
            }
            var checkouts = new List<string>();
            var removes = new List<string>();

            foreach (var c in changes)
            {
                if (c.Index == Models.ChangeState.Added)
                {
                    var fullpath = Native.OS.GetAbsPath(_repo.FullPath, c.Path);
                    if (File.Exists(fullpath))
                        removes.Add(c.Path);
                }
                else if (c.Index == Models.ChangeState.Renamed)
                {
                    var old = Native.OS.GetAbsPath(_repo.FullPath, c.Path);
                    if (File.Exists(old))
                        removes.Add(c.Path);

                    checkouts.Add(c.OriginalPath);
                }
                else
                {
                    checkouts.Add(c.Path);
                }
            }

            if (removes.Count > 0)
                await new Commands.Remove(_repo.FullPath, removes).ExecAsync();

            if (checkouts.Count > 0)
                await new Commands.Checkout(_repo.FullPath).MultipleFilesWithRevisionAsync(checkouts, _baseHead.SHA);
        }

        public async Task ResetMultipleToRightAsync(List<Models.Change> changes)
        {
            if (!_repo.IsLocal)
            {
                await _repo.RestoreComparisonAsync(changes, _based, _to, false);
                return;
            }
            var checkouts = new List<string>();
            var removes = new List<string>();

            foreach (var c in changes)
            {
                if (c.Index == Models.ChangeState.Deleted)
                {
                    var fullpath = Native.OS.GetAbsPath(_repo.FullPath, c.Path);
                    if (File.Exists(fullpath))
                        removes.Add(c.Path);
                }
                else if (c.Index == Models.ChangeState.Renamed)
                {
                    var renamed = Native.OS.GetAbsPath(_repo.FullPath, c.OriginalPath);
                    if (File.Exists(renamed))
                        removes.Add(c.OriginalPath);

                    checkouts.Add(c.Path);
                }
                else
                {
                    checkouts.Add(c.Path);
                }
            }

            if (removes.Count > 0)
                await new Commands.Remove(_repo.FullPath, removes).ExecAsync();

            if (checkouts.Count > 0)
                await new Commands.Checkout(_repo.FullPath).MultipleFilesWithRevisionAsync(checkouts, _toHead.SHA);
        }

        public async Task<bool> SaveChangesAsPatchAsync(List<Models.Change> changes, string saveTo)
        {
            if (!_repo.IsLocal)
                return await RemoteMedia.SavePatchAsync(_repo, changes, _based, _to, saveTo);
            return await Commands.SaveChangesAsPatch.ProcessRevisionCompareChangesAsync(_repo.FullPath, changes, _based, _to, saveTo);
        }

        public void CherryPick(List<Models.Commit> commits)
        {
            if (IsOpen && _repo.CanManageLayout())
                _repo.ShowPopup(new CherryPick(_repo, commits));
        }

        private async Task LoadRemoteCommitsAsync()
        {
            try
            {
                if (!IsOpen)
                    return;
                BaseHead = await _repo.Remote.GetCommitAsync(_based);
                if (!IsOpen)
                    return;
                ToHead = await _repo.Remote.GetCommitAsync(_to);
                if (BaseHead == null || ToHead == null)
                    return;
                RightOnlyCommits = await PickableAsync(_based, _to);
                LeftOnlyCommits = await PickableAsync(_to, _based);
            }
            finally
            {
                IsLoadingPickableCommits = false;
            }

            async Task<List<Models.Commit>> PickableAsync(string left, string right)
            {
                var commits = new List<Models.Commit>();
                while (IsOpen)
                {
                    var page = await _repo.Remote.CallAsync("history.page", new()
                    {
                        Action = "pickable",
                        Left = left,
                        Right = right,
                        Offset = commits.Count,
                    });
                    commits.AddRange(page.Commits.ConvertAll(RemoteRepository.ToCommit));
                    if (!page.More || page.Commits.Count == 0)
                        break;
                }
                return commits;
            }
        }

        private void UpdatePickableCommits()
        {
            IsLoadingPickableCommits = true;

            Task.Run(async () =>
            {
                var rightOnly = await new Commands.QueryPickableCommits(_repo.FullPath, _baseHead.SHA, _toHead.SHA)
                    .GetResultAsync()
                    .ConfigureAwait(false);

                var leftOnly = await new Commands.QueryPickableCommits(_repo.FullPath, _toHead.SHA, _baseHead.SHA)
                    .GetResultAsync()
                    .ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    LeftOnlyCommits = leftOnly;
                    RightOnlyCommits = rightOnly;
                    IsLoadingPickableCommits = false;
                });
            });
        }

        private void UpdateChanges()
        {
            IsLoadingChanges = true;
            VisibleChanges = [];
            ChangeSelection = new(null);

            if (!_repo.IsLocal)
            {
                _changes = [];
                TotalChanges = 0;
                var left = _based;
                var right = _to;
                _ = _repo.Remote.ReadAsync(async () =>
                {
                    try
                    {
                        var changes = await _repo.Remote.CompareAsync(left, right);
                        if (!IsOpen || _based != left || _to != right)
                            return;
                        _changes = changes;
                        TotalChanges = changes.Count;
                        RefreshVisibleChanges();
                        if (VisibleChanges.Count > 0)
                            ChangeSelection = new(VisibleChanges.GetRange(0, 1));
                    }
                    finally
                    {
                        if (_based == left && _to == right)
                            IsLoadingChanges = false;
                    }
                });
                return;
            }

            Task.Run(async () =>
            {
                _changes = await new Commands.CompareRevisions(_repo.FullPath, _based, _to)
                    .ReadAsync()
                    .ConfigureAwait(false);

                var visible = _changes;
                if (!string.IsNullOrWhiteSpace(_searchFilter))
                {
                    visible = new List<Models.Change>();
                    foreach (var c in _changes)
                    {
                        if (c.Path.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase))
                            visible.Add(c);
                    }
                }

                Dispatcher.UIThread.Post(() =>
                {
                    TotalChanges = _changes.Count;
                    VisibleChanges = visible;
                    IsLoadingChanges = false;

                    if (VisibleChanges.Count > 0)
                        ChangeSelection = new(VisibleChanges.GetRange(0, 1));
                });
            });
        }

        private void RefreshVisibleChanges()
        {
            if (_changes == null)
                return;

            if (string.IsNullOrEmpty(_searchFilter))
            {
                VisibleChanges = _changes;
            }
            else
            {
                var visible = new List<Models.Change>();
                foreach (var c in _changes)
                {
                    if (c.Path.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase))
                        visible.Add(c);
                }

                VisibleChanges = visible;
            }
        }

        private string GetName(object obj)
        {
            return obj switch
            {
                Models.Branch b => b.FriendlyName,
                Models.Tag t => t.Name,
                Models.Commit c => c.SHA.Substring(0, 10),
                _ => "HEAD",
            };
        }

        private string GetSHA(object obj)
        {
            return obj switch
            {
                Models.Branch b => b.Head,
                Models.Tag t => t.SHA,
                Models.Commit c => c.SHA,
                _ => "HEAD",
            };
        }

        private Repository _repo;
        private bool _closed;
        private bool _isLoadingChanges = true;
        private bool _isLoadingPickableCommits = true;
        private bool _isViewChanges = true;
        private bool _canResetFiles = false;
        private string _based = string.Empty;
        private string _to = string.Empty;
        private string _baseName = string.Empty;
        private string _toName = string.Empty;
        private Models.Commit _baseHead = null;
        private Models.Commit _toHead = null;
        private int _totalChanges = 0;
        private List<Models.Change> _changes = null;
        private List<Models.Change> _visibleChanges = null;
        private ChangeSelection _changeSelection = new(null);
        private List<Models.Commit> _leftOnlyCommits = [];
        private List<Models.Commit> _rightOnlyCommits = [];
        private string _searchFilter = string.Empty;
        private DiffContext _diffContext = null;
    }
}
