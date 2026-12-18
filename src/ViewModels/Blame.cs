using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class Blame : ObservableObject
    {
        public string File
        {
            get => _file;
            private set => SetProperty(ref _file, value);
        }

        public bool IgnoreWhitespace
        {
            get => _ignoreWhitespace;
            set
            {
                if (SetProperty(ref _ignoreWhitespace, value))
                    SetBlameData(_navigationHistory[_navigationActiveIndex]);
            }
        }

        public Models.Commit Revision
        {
            get => _revision;
            private set => SetProperty(ref _revision, value);
        }

        public Models.Commit PrevRevision
        {
            get => _prevRevision;
            private set => SetProperty(ref _prevRevision, value);
        }

        public Models.BlameData Data
        {
            get => _data;
            private set
            {
                if (SetProperty(ref _data, value))
                    OnPropertyChanged(nameof(IsBinary));
            }
        }

        public bool IsBinary
        {
            get => _data?.IsBinary ?? false;
        }

        public bool CanBack
        {
            get => _navigationActiveIndex > 0;
        }

        public bool CanForward
        {
            get => _navigationActiveIndex < _navigationHistory.Count - 1;
        }

        public Blame(string repo, string file, Models.Commit commit)
        {
            var sha = commit.SHA.Substring(0, 10);
            _repo = repo;
            _navigationHistory.Add(new RevisionInfo(file, sha));
            SetBlameData(_navigationHistory[_navigationActiveIndex]);
        }

        internal Blame(Repository repo, string file, string revision)
        {
            _ssh = repo;
            _navigationHistory.Add(new RevisionInfo(file, revision));
            SetBlameData(_navigationHistory[0]);
        }

        public async Task<string> GetCommitMessageAsync(string sha)
        {
            if (_commitMessages.TryGetValue(sha, out var msg))
                return msg;

            if (_ssh != null)
            {
                if (_ssh.Remote.Workspace != _ssh)
                    return sha;
                await _ssh.Remote.ReadAsync(async () =>
                    msg = (await _ssh.Remote.CallAsync("history.detail", new() { Right = sha })).Text);
                msg ??= sha;
            }
            else
                msg = new Commands.QueryCommitFullMessage(_repo, sha).GetResult();
            _commitMessages[sha] = msg;
            return msg;
        }

        public void Back()
        {
            if (_navigationActiveIndex <= 0)
                return;

            _navigationActiveIndex--;
            OnPropertyChanged(nameof(CanBack));
            OnPropertyChanged(nameof(CanForward));
            NavigateToCommit(_navigationHistory[_navigationActiveIndex]);
        }

        public void Forward()
        {
            if (_navigationActiveIndex >= _navigationHistory.Count - 1)
                return;

            _navigationActiveIndex++;
            OnPropertyChanged(nameof(CanBack));
            OnPropertyChanged(nameof(CanForward));
            NavigateToCommit(_navigationHistory[_navigationActiveIndex]);
        }

        public void GotoPrevRevision()
        {
            if (_prevRevision != null)
                NavigateToCommit(_previousFile ?? _file, _ssh == null ? _prevRevision.SHA[..10] : _prevRevision.SHA, true);
        }

        public void NavigateToCommit(string file, string sha, bool changeBlame)
        {
            if (_ssh != null)
            {
                if (_ssh.Remote.Workspace != _ssh)
                    return;
                _ssh.NavigateToCommit(sha);
            }
            else if (App.GetLauncher() is { Pages: { } pages })
            {
                foreach (var page in pages)
                {
                    if (page.Data is Repository repo && repo.FullPath.Equals(_repo))
                    {
                        repo.NavigateToCommit(sha);
                        break;
                    }
                }
            }

            if (!changeBlame || (File == file && Revision?.SHA.StartsWith(sha, StringComparison.Ordinal) == true))
                return;

            var count = _navigationHistory.Count;
            if (_navigationActiveIndex < count - 1)
                _navigationHistory.RemoveRange(_navigationActiveIndex + 1, count - _navigationActiveIndex - 1);

            var rev = new RevisionInfo(file, sha);
            _navigationHistory.Add(rev);
            _navigationActiveIndex++;
            OnPropertyChanged(nameof(CanBack));
            OnPropertyChanged(nameof(CanForward));
            SetBlameData(rev);
        }

        private void NavigateToCommit(RevisionInfo rev)
        {
            NavigateToCommit(rev.File, rev.SHA, false);
            if (File != rev.File || Revision?.SHA.StartsWith(rev.SHA, StringComparison.Ordinal) != true)
                SetBlameData(rev);
        }

        private static Models.BlameData MapBlame(Contracts.Reply reply)
        {
            if (reply.State == "binary")
                return new() { IsBinary = true };

            var data = new Models.BlameData { Content = reply.Text };
            var remaining = reply.Text.AsSpan().Count('\n') + 1;
            if (remaining > 200000)
                throw new Contracts.RepositoryException("Blame exceeds the preview limit.", -32030);
            foreach (var group in reply.Blame)
            {
                if (group.Lines <= 0 || group.Lines > remaining || group.Oid?.Length is not (40 or 64) ||
                    group.Time > 253402300799)
                    throw new Contracts.RepositoryException("Invalid blame data.");
                remaining -= group.Lines;
                for (int i = 0; i < group.Lines; i++)
                {
                    data.LineInfos.Add(new()
                    {
                        IsFirstInGroup = i == 0,
                        CommitSHA = group.Oid,
                        File = group.Path,
                        Author = group.Author,
                        Timestamp = group.Time,
                    });
                }
            }
            return data;
        }

        private async Task LoadRemoteAsync(RevisionInfo rev, CancellationToken token)
        {
            try
            {
                var reply = await _ssh.Remote.CallAsync("media.blame", new()
                {
                    Path = rev.File,
                    Right = rev.SHA,
                    IgnoreWhitespace = _ignoreWhitespace,
                });
                if (token.IsCancellationRequested)
                    return;
                var data = await Task.Run(() => MapBlame(reply));
                if (token.IsCancellationRequested)
                    return;

                Models.Commit CommitAt(int i) => reply.Versions?.Count > i
                    ? new() { SHA = reply.Versions[i].Oid, Subject = reply.Versions[i].Subject }
                    : null;
                Revision = CommitAt(0);
                PrevRevision = CommitAt(1);
                _previousFile = PrevRevision != null ? reply.Versions[1].Change.Path : null;
                Data = data;
            }
            finally
            {
                if (!token.IsCancellationRequested && Data == null)
                    Data = new Models.BlameData { IsBinary = true };
            }
        }

        private void SetBlameData(RevisionInfo rev)
        {
            if (_cancellationSource is { IsCancellationRequested: false })
                _cancellationSource.Cancel();

            _cancellationSource = new CancellationTokenSource();
            var token = _cancellationSource.Token;

            File = rev.File;
            if (_ssh != null)
            {
                if (_ssh.Remote.Workspace != _ssh)
                    return;
                Data = null;
                Revision = null;
                PrevRevision = null;
                _ = _ssh.Remote.ReadAsync(() => LoadRemoteAsync(rev, token));
                return;
            }

            Task.Run(async () =>
            {
                var argsBuilder = new StringBuilder();
                argsBuilder
                    .Append("--date-order -n 2 ")
                    .Append(rev.SHA)
                    .Append(" -- ")
                    .Append(rev.File.Quoted());

                var commits = await new Commands.QueryCommits(_repo, argsBuilder.ToString(), false)
                    .GetResultAsync()
                    .ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        Revision = commits.Count > 0 ? commits[0] : null;
                        PrevRevision = commits.Count > 1 ? commits[1] : null;
                    }
                });
            });

            Task.Run(async () =>
            {
                var result = await new Commands.Blame(_repo, rev.File, rev.SHA, _ignoreWhitespace)
                    .ReadAsync()
                    .ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        Data = result;
                });
            }, token);
        }

        private class RevisionInfo
        {
            public string File { get; set; } = string.Empty;
            public string SHA { get; set; } = string.Empty;

            public RevisionInfo(string file, string sha)
            {
                File = file;
                SHA = sha;
            }
        }

        private readonly Repository _ssh;
        private string _previousFile;
        private string _repo;
        private string _file;
        private bool _ignoreWhitespace = false;
        private Models.Commit _revision;
        private Models.Commit _prevRevision;
        private CancellationTokenSource _cancellationSource = null;
        private int _navigationActiveIndex = 0;
        private List<RevisionInfo> _navigationHistory = [];
        private Models.BlameData _data = null;
        private Dictionary<string, string> _commitMessages = new();
    }
}
