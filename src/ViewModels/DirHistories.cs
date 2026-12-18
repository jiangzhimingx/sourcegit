using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class DirHistories : ObservableObject
    {
        public string Title
        {
            get;
        }

        public bool IsLoading
        {
            get => _isLoading;
            private set => SetProperty(ref _isLoading, value);
        }

        public List<Models.Commit> Commits
        {
            get => _commits;
            private set => SetProperty(ref _commits, value);
        }

        public Models.Commit SelectedCommit
        {
            get => _selectedCommit;
            set
            {
                if (SetProperty(ref _selectedCommit, value))
                    Detail.Commit = value;
            }
        }

        public CommitDetail Detail
        {
            get => _detail;
        }

        public DirHistories(Repository repo, string dir, string revision = null)
        {
            if (!string.IsNullOrEmpty(revision))
                Title = $"{dir} @ {revision}";
            else
                Title = dir;

            _repo = repo;
            _detail = new CommitDetail(repo, null);
            _detail.SearchChangeFilter = dir;
            if (repo.Remote is { } remote)
            {
                _ = remote.ReadAsync(async () =>
                {
                    try
                    {
                        var tip = string.IsNullOrEmpty(revision) ? repo.CurrentBranch?.Head : revision;
                        if (string.IsNullOrEmpty(tip))
                            return;
                        var commits = new List<Models.Commit>();
                        while (remote.Workspace == repo && commits.Count < 10000)
                        {
                            var result = await remote.CallAsync("history.page", new()
                            {
                                Path = dir.TrimEnd('/'),
                                Right = tip,
                                DateOrder = true,
                                Offset = commits.Count,
                            });
                            commits.AddRange(result.Commits.ConvertAll(RemoteRepository.ToCommit));
                            if (!result.More || result.Commits.Count == 0)
                                break;
                        }
                        if (remote.Workspace == repo)
                        {
                            Commits = commits;
                            if (commits.Count > 0)
                                SelectedCommit = commits[0];
                        }
                    }
                    finally
                    {
                        IsLoading = false;
                    }
                });
                return;
            }

            Task.Run(async () =>
            {
                var argsBuilder = new StringBuilder();
                argsBuilder
                    .Append("--date-order -n 10000 ")
                    .Append(revision ?? string.Empty)
                    .Append(" -- ")
                    .Append(dir.Quoted());

                var commits = await new Commands.QueryCommits(_repo.FullPath, argsBuilder.ToString(), false)
                    .GetResultAsync()
                    .ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    Commits = commits;
                    IsLoading = false;

                    if (commits.Count > 0)
                        SelectedCommit = commits[0];
                });
            });
        }

        public DirHistories(string repoPath, string dir)
        {
            Title = dir;

            var gitDir = new Commands.QueryGitDir(repoPath).GetResult();
            _repo = new Repository(true, repoPath, gitDir); // Trait repository as a bare repository to disable some file operations.
            _repo.RefreshBranches();

            _detail = new CommitDetail(_repo, null);
            _detail.SearchChangeFilter = dir;

            Task.Run(async () =>
            {
                var argsBuilder = new StringBuilder();
                argsBuilder
                    .Append("--date-order -n 10000 -- ")
                    .Append(dir.Quoted());

                var commits = await new Commands.QueryCommits(_repo.FullPath, argsBuilder.ToString(), false)
                    .GetResultAsync()
                    .ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    Commits = commits;
                    IsLoading = false;

                    if (commits.Count > 0)
                        SelectedCommit = commits[0];
                });
            });
        }

        public void NavigateToCommit(Models.Commit commit)
        {
            _repo.NavigateToCommit(commit.SHA);
        }

        public async Task<string> GetCommitFullMessageAsync(Models.Commit commit)
        {
            var sha = commit.SHA;
            if (_cachedCommitFullMessage.TryGetValue(sha, out var msg))
                return msg;

            if (_repo.Remote is { } remote)
            {
                if (remote.Workspace != _repo)
                    return commit.Subject;
                await remote.ReadAsync(async () =>
                    msg = (await remote.CallAsync("history.detail", new() { Right = sha })).Text);
                msg ??= commit.Subject;
            }
            else
                msg = new Commands.QueryCommitFullMessage(_repo.FullPath, sha).GetResult();
            _cachedCommitFullMessage[sha] = msg;
            return msg;
        }

        private Repository _repo = null;
        private bool _isLoading = true;
        private List<Models.Commit> _commits = [];
        private Models.Commit _selectedCommit = null;
        private CommitDetail _detail = null;
        private Dictionary<string, string> _cachedCommitFullMessage = new();
    }
}
