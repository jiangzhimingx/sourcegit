using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class LFSLocks : ObservableObject
    {
        public bool IsRemote => !_repo.IsLocal;

        public string Error
        {
            get => _error;
            private set => SetProperty(ref _error, value);
        }

        public bool HasValidUserName
        {
            get => _hasValidUsername;
            private set => SetProperty(ref _hasValidUsername, value);
        }

        public bool IsLoading
        {
            get => _isLoading;
            private set => SetProperty(ref _isLoading, value);
        }

        public bool ShowOnlyMyLocks
        {
            get => _showOnlyMyLocks;
            set
            {
                if (SetProperty(ref _showOnlyMyLocks, value))
                    UpdateVisibleLocks();
            }
        }

        public List<Models.LFSLock> VisibleLocks
        {
            get => _visibleLocks;
            private set => SetProperty(ref _visibleLocks, value);
        }

        public LFSLocks(Repository repo, string remote)
        {
            _repo = repo;
            _remote = remote;

            if (IsRemote)
            {
                _ = LoadRemoteAsync();
                return;
            }

            Task.Run(async () =>
            {
                _userName = await new Commands.Config(repo.FullPath).GetAsync("user.name").ConfigureAwait(false);
                _cachedLocks = await new Commands.LFS(_repo.FullPath).GetLocksAsync(_remote).ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    UpdateVisibleLocks();
                    IsLoading = false;
                    HasValidUserName = !string.IsNullOrEmpty(_userName);
                });
            });
        }

        private async Task LoadRemoteAsync()
        {
            var remote = _repo.Remote;
            if (remote.Workspace != _repo)
                return;
            IsLoading = true;
            HasValidUserName = false;
            await remote.ReadAsync(async () =>
            {
                var result = await remote.CallAsync("lfs.locks", new() { Target = _remote });
                _myLockIds = result.LfsLocks.Where(x => x.IsMine).Select(x => x.Id).ToHashSet();
                _cachedLocks = result.LfsLocks.ConvertAll(x => new Models.LFSLock
                {
                    ID = x.Id,
                    Path = x.Path,
                    Owner = new Models.LFSLockOwner { Name = x.Owner },
                });
                UpdateVisibleLocks();
                HasValidUserName = true;
            });
            Error = HasValidUserName ? null : remote.Error;
            IsLoading = false;
        }

        private async Task UnlockRemoteAsync(string[] ids, bool force)
        {
            var remote = _repo.Remote;
            if (remote.Workspace != _repo || !remote.CanSync || ids.Length == 0)
                return;
            IsLoading = true;
            var success = await remote.WriteAsync(new() { Action = "lfs-unlock", Target = _remote, LfsLockIds = ids, Force = force });
            var error = success ? null : remote.Error;
            // A batch may have released some locks before an upstream error.
            await LoadRemoteAsync();
            if (!string.IsNullOrEmpty(error))
                Error = error;
        }

        public async Task UnlockAsync(Models.LFSLock lfsLock, bool force)
        {
            if (_isLoading || lfsLock == null)
                return;
            if (IsRemote)
            {
                await UnlockRemoteAsync([lfsLock.ID], force);
                return;
            }

            IsLoading = true;

            var succ = await _repo.UnlockLFSFileAsync(_remote, lfsLock.Path, force, false);
            if (succ)
            {
                _cachedLocks.Remove(lfsLock);
                UpdateVisibleLocks();
            }

            IsLoading = false;
        }

        public async Task UnlockAllMyLocksAsync()
        {
            if (_isLoading)
                return;
            if (IsRemote)
            {
                await UnlockRemoteAsync([.. _myLockIds], false);
                return;
            }
            if (string.IsNullOrEmpty(_userName))
                return;

            var locks = new List<string>();
            foreach (var lfsLock in _cachedLocks)
            {
                if (lfsLock.Owner.Name.Equals(_userName, StringComparison.Ordinal))
                    locks.Add(lfsLock.Path);
            }

            if (locks.Count == 0)
                return;

            IsLoading = true;

            var log = _repo.CreateLog("Unlock LFS Locks");
            var succ = await new Commands.LFS(_repo.FullPath).Use(log).UnlockMultipleAsync(_remote, locks, true);
            if (succ)
            {
                _cachedLocks.RemoveAll(lfsLock => lfsLock.Owner.Name.Equals(_userName, StringComparison.Ordinal));
                UpdateVisibleLocks();
            }

            log.Complete();
            IsLoading = false;
        }

        private void UpdateVisibleLocks()
        {
            var visible = new List<Models.LFSLock>();

            if (!_showOnlyMyLocks)
            {
                visible.AddRange(_cachedLocks);
            }
            else
            {
                foreach (var lfsLock in _cachedLocks)
                {
                    if (IsRemote ? _myLockIds.Contains(lfsLock.ID) : lfsLock.Owner.Name.Equals(_userName, StringComparison.Ordinal))
                        visible.Add(lfsLock);
                }
            }

            VisibleLocks = visible;
        }

        private string _error;
        private HashSet<string> _myLockIds = [];
        private readonly Repository _repo;
        private readonly string _remote;
        private bool _isLoading = true;
        private List<Models.LFSLock> _cachedLocks = [];
        private List<Models.LFSLock> _visibleLocks = [];
        private bool _showOnlyMyLocks = false;
        private string _userName;
        private bool _hasValidUsername;
    }
}
