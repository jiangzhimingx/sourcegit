using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class FileHistoriesRevisionFile(string path, object content = null, bool canOpenWithDefaultEditor = false)
    {
        public string Path { get; set; } = path;
        public object Content { get; set; } = content;
        public bool CanOpenWithDefaultEditor { get; set; } = canOpenWithDefaultEditor;
    }

    public class FileHistoriesSingleRevisionViewMode
    {
        public bool IsDiff
        {
            get;
            set;
        } = true;
    }

    public class FileHistoriesSingleRevision : ObservableObject
    {
        public bool CanRestore => _ssh == null || _ssh.CanEdit;

        public bool IsDiffMode
        {
            get => _viewMode.IsDiff;
            set
            {
                if (_viewMode.IsDiff != value)
                {
                    _viewMode.IsDiff = value;
                    RefreshViewContent();
                }
            }
        }

        public object ViewContent
        {
            get => _viewContent;
            set => SetProperty(ref _viewContent, value);
        }

        public FileHistoriesSingleRevision(string repo, Models.FileVersion revision, FileHistoriesSingleRevisionViewMode viewMode, Repository ssh = null)
        {
            _ssh = ssh;
            _repo = repo;
            _file = revision.Path;
            _revision = revision;
            _viewMode = viewMode;
            _viewContent = null;

            RefreshViewContent();
        }

        public void SetRevision(Models.FileVersion revision)
        {
            _file = revision.Path;
            _revision = revision;
            RefreshViewContent();
        }

        public async Task<bool> ResetToSelectedRevisionAsync()
        {
            if (_ssh != null)
                return _ssh.Remote.Workspace == _ssh && await _ssh.Remote.WriteAsync(new() { Action = "restore-revision", Path = _file, Right = _revision.SHA });
            return await new Commands.Checkout(_repo)
                .FileWithRevisionAsync(_file, $"{_revision.SHA}")
                .ConfigureAwait(false);
        }

        public async Task OpenWithDefaultEditorAsync()
        {
            if (_ssh != null || _viewContent is not FileHistoriesRevisionFile { CanOpenWithDefaultEditor: true })
                return;

            var fullPath = Native.OS.GetAbsPath(_repo, _file);
            var fileName = Path.GetFileNameWithoutExtension(fullPath) ?? "";
            var fileExt = Path.GetExtension(fullPath) ?? "";
            var tmpFile = Path.Combine(Path.GetTempPath(), $"{fileName}~{_revision.SHA.AsSpan(0, 10)}{fileExt}");

            await Commands.SaveRevisionFile
                .RunAsync(_repo, _revision.SHA, _file, tmpFile)
                .ConfigureAwait(false);

            Native.OS.OpenWithDefaultEditor(tmpFile);
        }

        private void RefreshViewContent()
        {
            if (_ssh?.Remote is { } remote)
            {
                var revision = _revision;
                var file = _file;
                ViewContent = null;
                if (remote.Workspace != _ssh)
                    return;
                if (_viewMode.IsDiff)
                {
                    ViewContent = new DiffContext(remote, revision.Change, revision.HasParent ? revision.Parent : null, revision.SHA);
                    return;
                }
                _ = remote.ReadAsync(async () =>
                {
                    var query = new Contracts.Query { Right = revision.SHA, Path = file, Action = "entry" };
                    var entries = await remote.CallAsync("history.tree", query);
                    object content = null;
                    if (entries.Entries.Count == 1)
                    {
                        var entry = entries.Entries[0];
                        if (entry.Type == "commit")
                            content = await remote.GetModuleRevisionAsync(file, entry.Oid);
                        else if (entry.Type == "blob")
                            content = await RemoteMedia.RevisionAsync(remote, file, revision.SHA);
                    }
                    if (_revision == revision && !_viewMode.IsDiff)
                        ViewContent = new FileHistoriesRevisionFile(file, content);
                });
                return;
            }
            if (_viewMode.IsDiff)
            {
                ViewContent = new DiffContext(_repo, new(_revision), _viewContent as DiffContext);
                return;
            }

            Task.Run(async () =>
            {
                var objs = await new Commands.QueryRevisionObjects(_repo, _revision.SHA, _file)
                    .GetResultAsync()
                    .ConfigureAwait(false);

                if (objs.Count == 0)
                {
                    Dispatcher.UIThread.Post(() => ViewContent = new FileHistoriesRevisionFile(_file));
                    return;
                }

                var revisionContent = await GetRevisionFileContentAsync(objs[0]).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => ViewContent = revisionContent);
            });
        }

        private async Task<object> GetRevisionFileContentAsync(Models.Object obj)
        {
            if (obj.Type == Models.ObjectType.Blob)
            {
                var isBinary = await new Commands.IsBinary(_repo, _revision.SHA, _file).GetResultAsync().ConfigureAwait(false);
                if (isBinary)
                {
                    var imgDecoder = ImageSource.GetDecoder(_file);
                    if (imgDecoder != Models.ImageDecoder.None)
                    {
                        var source = await ImageSource.FromRevisionAsync(_repo, _revision.SHA, _file, imgDecoder).ConfigureAwait(false);
                        var image = new Models.RevisionImageFile(_file, source.Bitmap, source.Size);
                        return new FileHistoriesRevisionFile(_file, image, true);
                    }

                    var size = await new Commands.QueryFileSize(_repo, _file, _revision.SHA).GetResultAsync().ConfigureAwait(false);
                    var binaryFile = new Models.RevisionBinaryFile(_repo, _file, _revision.SHA, size);
                    return new FileHistoriesRevisionFile(_file, binaryFile, true);
                }

                await using var contentStream = await Commands.QueryFileContent.RunAsync(_repo, _revision.SHA, _file).ConfigureAwait(false);
                var content = await new StreamReader(contentStream).ReadToEndAsync();
                var lfs = Models.LFSObject.Parse(content);
                if (lfs != null)
                {
                    var imgDecoder = ImageSource.GetDecoder(_file);
                    if (imgDecoder != Models.ImageDecoder.None)
                    {
                        var combined = new RevisionLFSImage(_repo, _file, lfs, imgDecoder);
                        return new FileHistoriesRevisionFile(_file, combined, true);
                    }

                    var rlfs = new Models.RevisionLFSObject() { Object = lfs };
                    return new FileHistoriesRevisionFile(_file, rlfs, true);
                }

                var txt = new Models.RevisionTextFile() { FileName = obj.Path, Content = content };
                return new FileHistoriesRevisionFile(_file, txt, true);
            }

            if (obj.Type == Models.ObjectType.Commit)
            {
                var submoduleRoot = Path.Combine(_repo, _file).Replace('\\', '/').TrimEnd('/');
                var module = await new Commands.QuerySubmoduleRevision(submoduleRoot, obj.SHA).GetResultAsync().ConfigureAwait(false);
                return new FileHistoriesRevisionFile(_file, module);
            }

            return new FileHistoriesRevisionFile(_file);
        }

        private string _repo = null;
        private readonly Repository _ssh;
        private string _file = null;
        private Models.FileVersion _revision = null;
        private FileHistoriesSingleRevisionViewMode _viewMode = null;
        private object _viewContent = null;
    }

    public class FileHistoriesCompareRevisions : ObservableObject
    {
        public Models.FileVersion StartPoint
        {
            get => _startPoint;
            set => SetProperty(ref _startPoint, value);
        }

        public Models.FileVersion EndPoint
        {
            get => _endPoint;
            set => SetProperty(ref _endPoint, value);
        }

        public DiffContext ViewContent
        {
            get => _viewContent;
            set => SetProperty(ref _viewContent, value);
        }

        public FileHistoriesCompareRevisions(string repo, Models.FileVersion start, Models.FileVersion end, Repository ssh = null)
        {
            _ssh = ssh;
            _repo = repo;
            _startPoint = start;
            _endPoint = end;
            _viewContent = CreateDiff();
        }

        public void Swap()
        {
            (StartPoint, EndPoint) = (_endPoint, _startPoint);
            ViewContent = CreateDiff();
        }

        private DiffContext CreateDiff()
        {
            if (_ssh == null)
                return new(_repo, new(_startPoint, _endPoint), _viewContent);
            return _ssh.Remote.Workspace == _ssh
                ? new DiffContext(_ssh.Remote, CompareChange(), _startPoint.SHA, _endPoint.SHA)
                : null;
        }

        private Models.Change CompareChange()
        {
            return new Models.Change
            {
                Path = _endPoint.Path,
                OriginalPath = _startPoint.Path != _endPoint.Path ? _startPoint.Path : "",
            };
        }

        public async Task<bool> SaveAsPatch(string saveTo)
        {
            if (_ssh != null)
                return await RemoteMedia.SavePatchAsync(_ssh, [CompareChange()], _startPoint.SHA, _endPoint.SHA, saveTo);
            return await Commands.SaveChangesAsPatch
                .ProcessRevisionCompareChangesAsync(_repo, _changes, _startPoint.SHA, _endPoint.SHA, saveTo)
                .ConfigureAwait(false);
        }

        private string _repo = null;
        private readonly Repository _ssh;
        private Models.FileVersion _startPoint = null;
        private Models.FileVersion _endPoint = null;
        private List<Models.Change> _changes = [];
        private DiffContext _viewContent = null;
    }

    public class FileHistories : ObservableObject
    {
        internal Repository Workspace => _ssh;

        public string Title
        {
            get;
        }

        public bool IsLoading
        {
            get => _isLoading;
            private set => SetProperty(ref _isLoading, value);
        }

        public List<Models.FileVersion> Revisions
        {
            get => _revisions;
            set => SetProperty(ref _revisions, value);
        }

        public List<Models.FileVersion> SelectedRevisions
        {
            get => _selectedRevisions;
            set
            {
                if (SetProperty(ref _selectedRevisions, value))
                    RefreshViewContent();
            }
        }

        public object ViewContent
        {
            get => _viewContent;
            private set => SetProperty(ref _viewContent, value);
        }

        public FileHistories(Repository ssh, string file, string commit = null)
        {
            _ssh = ssh;
            _repo = ssh.FullPath;
            Title = string.IsNullOrEmpty(commit) ? file : $"{file} @ {commit}";
            _ = ssh.Remote.ReadAsync(async () =>
            {
                try
                {
                    if (ssh.Remote.Workspace != ssh)
                        return;
                    var result = await ssh.Remote.CallAsync("history.file", new Contracts.Query
                    {
                        Path = file,
                        Right = string.IsNullOrEmpty(commit) ? null : commit,
                    });
                    Revisions = result.Versions.ConvertAll(v => new Models.FileVersion
                    {
                        SHA = v.Oid,
                        Parent = v.Parent,
                        HasParent = !string.IsNullOrEmpty(v.Parent),
                        Author = Models.User.FindOrAdd($"{v.Author}±{v.Email}"),
                        AuthorTime = v.Time,
                        Subject = v.Subject,
                        Change = Repository.ToChange(v.Change),
                    });
                }
                finally
                {
                    IsLoading = false;
                }
            });
        }

        public FileHistories(string repo, string file, string commit = null)
        {
            if (!string.IsNullOrEmpty(commit))
                Title = $"{file} @ {commit}";
            else
                Title = file;

            _repo = repo;

            Task.Run(async () =>
            {
                var revisions = await new Commands.QueryFileHistory(_repo, file, commit)
                    .GetResultAsync()
                    .ConfigureAwait(false);

                Dispatcher.UIThread.Post(() =>
                {
                    IsLoading = false;
                    Revisions = revisions;
                });
            });
        }

        public void NavigateToCommit(Models.FileVersion revision)
        {
            if (_ssh != null)
            {
                if (_ssh.Remote.Workspace == _ssh)
                    _ssh.NavigateToCommit(revision.SHA);
                return;
            }
            var launcher = App.GetLauncher();
            if (launcher != null)
            {
                foreach (var page in launcher.Pages)
                {
                    if (page.Data is Repository repo && repo.FullPath.Equals(_repo, StringComparison.Ordinal))
                    {
                        repo.NavigateToCommit(revision.SHA);
                        break;
                    }
                }
            }
        }

        public async Task<string> GetCommitFullMessageAsync(Models.FileVersion revision)
        {
            var sha = revision.SHA;
            if (_fullCommitMessages.TryGetValue(sha, out var msg))
                return msg;

            if (_ssh != null)
            {
                if (_ssh.Remote.Workspace != _ssh)
                    return revision.Subject;
                await _ssh.Remote.ReadAsync(async () =>
                {
                    msg = (await _ssh.Remote.CallAsync("history.detail", new Contracts.Query { Right = sha })).Text;
                });
                msg ??= revision.Subject;
            }
            else
                msg = new Commands.QueryCommitFullMessage(_repo, sha).GetResult();
            _fullCommitMessages[sha] = msg;
            return msg;
        }

        private void RefreshViewContent()
        {
            var count = _selectedRevisions?.Count ?? 0;
            if (count == 0)
            {
                ViewContent = null;
            }
            else if (count == 1)
            {
                if (_viewContent is FileHistoriesSingleRevision single)
                    single.SetRevision(_selectedRevisions[0]);
                else
                    ViewContent = new FileHistoriesSingleRevision(_repo, _selectedRevisions[0], _viewMode, _ssh);
            }
            else if (count == 2)
            {
                ViewContent = new FileHistoriesCompareRevisions(_repo, _selectedRevisions[0], _selectedRevisions[1], _ssh);
            }
            else
            {
                ViewContent = _selectedRevisions.Count;
            }
        }

        private readonly Repository _ssh;
        private readonly string _repo = null;
        private bool _isLoading = true;
        private FileHistoriesSingleRevisionViewMode _viewMode = new();
        private List<Models.FileVersion> _revisions = null;
        private List<Models.FileVersion> _selectedRevisions = [];
        private Dictionary<string, string> _fullCommitMessages = new();
        private object _viewContent = null;
    }
}
