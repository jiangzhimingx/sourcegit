using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public partial class DiffContext : ObservableObject
    {
        public string Title
        {
            get;
        }

        public int OldMode
        {
            get => _oldMode;
            private set => SetProperty(ref _oldMode, value);
        }

        public int NewMode
        {
            get => _newMode;
            private set => SetProperty(ref _newMode, value);
        }

        public bool IsTextDiff
        {
            get => _isTextDiff;
            private set => SetProperty(ref _isTextDiff, value);
        }

        public bool IsIgnoreWhitespaceVisible
        {
            get => _isIgnoreWhitespaceVisible;
            private set => SetProperty(ref _isIgnoreWhitespaceVisible, value);
        }

        public object Content
        {
            get => _content;
            private set => SetProperty(ref _content, value);
        }

        public int UnifiedLines
        {
            get => _unifiedLines;
            private set => SetProperty(ref _unifiedLines, value);
        }

        public DiffContext(string repo, Models.DiffOption option, DiffContext previous = null)
        {
            _repo = repo;
            _option = option;

            if (previous != null)
            {
                _isTextDiff = previous._isTextDiff;
                _isIgnoreWhitespaceVisible = previous._isIgnoreWhitespaceVisible;
                _content = previous._content;
                _oldMode = previous._oldMode;
                _newMode = previous._newMode;
                _unifiedLines = previous._unifiedLines;
                _info = previous._info;
            }

            if (string.IsNullOrEmpty(_option.OrgPath) || _option.OrgPath == "/dev/null")
                Title = _option.Path;
            else
                Title = $"{_option.OrgPath} → {_option.Path}";

            LoadContent();
        }

        public bool IsLocal => _remote == null;
        public bool CanStageRemote => _stageRequest != null && _remote.CanWrite &&
            _remote.Workspace?.WorkingCopy.DetailContext == this;

        internal bool Matches(string path, bool staged) => _query is { Right: null } && _query.Path == path && _query.Staged == staged;

        internal void StageRemote()
        {
            if (CanStageRemote)
                _remote.Write(_stageRequest);
        }

        internal DiffContext(RemoteRepository remote, Models.Change change, string left, string right,
            bool staged = false, string module = null)
        {
            _remote = remote;
            _workspace = remote.Workspace;
            _query = new Contracts.Query { Path = change.Path, Left = left, Right = right, Staged = staged, Module = module, Amend = staged && _workspace?.WorkingCopy.UseAmend == true };
            _option = right == null ? new Models.DiffOption(change, !staged) { IsRemote = true } :
                new Models.DiffOption(left, right, change) { IsRemote = true };
            Title = string.IsNullOrEmpty(change.OriginalPath) ? change.Path : $"{change.OriginalPath} → {change.Path}";
            LoadRemote();
        }

        private void LoadRemote()
        {
            if (_workspace == null || _remote.Workspace != _workspace)
                return;
            var version = ++_remoteVersion;
            _query = _query with
            {
                ContextLines = Preferences.Instance.UseFullTextDiff ? 1000000 : UnifiedLines,
                IgnoreWhitespace = Preferences.Instance.IgnoreWhitespaceChangesInDiff,
            };
            var query = _query;
            _stageRequest = null;
            _option.SupportsRemoteHunks = false;
            _ = _remote.ReadAsync(async () =>
            {
                var reply = await _remote.CallAsync("diff.open", query);
                if (version != _remoteVersion || _remote.Workspace != _workspace)
                    return;
                var result = await Task.Run(() => Commands.Diff.Parse(reply.Text));
                if (version != _remoteVersion || _remote.Workspace != _workspace)
                    return;
                if (query.Right == null && _remote.CanWrite)
                {
                    _stageRequest = query with { Expected = reply.Fingerprint, Action = query.Staged ? "unstage" : "stage" };
                    _option.SupportsRemoteHunks = CanSelectRemoteLines(result, query);
                }
                IsTextDiff = result.TextDiff != null;
                IsIgnoreWhitespaceVisible = !result.IsBinary && result.LFSDiff == null && !result.IsSubmoduleChange;
                OldMode = result.OldMode;
                NewMode = result.NewMode;
                if (result.LFSDiff != null)
                    Content = query.Module == null ? LFSImageDiff.FromRemote(_remote, query.Path, result.LFSDiff) : result.LFSDiff;
                else if (result.IsBinary)
                {
                    var binary = await RemoteBinaryAsync(query, result);
                    if (version == _remoteVersion && _remote.Workspace == _workspace)
                        Content = binary;
                }
                else if (result.IsSubmoduleChange && query.Module == null)
                {
                    var module = new Models.SubmoduleDiff
                    {
                        Remote = _remote,
                        ModulePath = query.Path,
                        FullPath = _remote.Workspace.GetDisplayPath(query.Path),
                        Old = await _remote.GetModuleRevisionAsync(query.Path, result.OldHash),
                        New = await _remote.GetModuleRevisionAsync(query.Path,
                            reply.Text.Contains($"+Subproject commit {result.NewHash}-dirty", StringComparison.Ordinal)
                                ? result.NewHash + "-dirty" : result.NewHash),
                    };
                    if (version == _remoteVersion)
                        Content = module;
                }
                else if (result.TextDiff is { } data)
                    Content = Preferences.Instance.UseSideBySideDiff && !data.IsNewOrDeletedFile
                        ? new TwoSideTextDiff(_option, data, _content as TextDiffContext)
                        : new CombinedTextDiff(_option, data, _content as TextDiffContext);
                else if (IsEmptyFileHash(result.OldHash) || IsEmptyFileHash(result.NewHash))
                    Content = new Models.EmptyFile();
                else
                    Content = string.IsNullOrEmpty(reply.Text) ? new Models.NoOrEOLChange() : reply.Text;
            });
        }

        private async Task<object> RemoteBinaryAsync(Contracts.Query query, Models.DiffResult result)
        {
            var decoder = ImageSource.GetDecoder(query.Path);
            var worktreeDiff = query.Right == null;
            var original = string.IsNullOrEmpty(_option.OrgPath) || _option.OrgPath == "/dev/null" ||
                (worktreeDiff && !query.Staged) ? query.Path : _option.OrgPath;
            var left = query.Amend ? _workspace.WorkingCopy.AmendParent : worktreeDiff && query.Staged ? _workspace.CurrentBranch?.Head : query.Left;
            var old = new Contracts.Reply();
            var current = new Contracts.Reply();
            if (IsNonZeroHash(result.OldHash))
            {
                old = await RemoteMedia.ReadAsync(_remote, new()
                {
                    Path = original,
                    Module = query.Module,
                    Right = string.IsNullOrEmpty(left) ? null : left,
                    Staged = worktreeDiff && !query.Staged,
                    Action = decoder == Models.ImageDecoder.None ? "size" : null,
                });
            }
            if (IsNonZeroHash(result.NewHash))
            {
                current = await RemoteMedia.ReadAsync(_remote, new()
                {
                    Path = query.Path,
                    Module = query.Module,
                    Staged = query.Staged,
                    Right = string.IsNullOrEmpty(query.Right) ? null : query.Right,
                });
            }
            if (decoder != Models.ImageDecoder.None)
            {
                var images = await Task.Run(() => new Models.ImageDiff
                {
                    Old = ImageSource.FromRemote(old.Data, decoder).Bitmap,
                    New = ImageSource.FromRemote(current.Data, decoder).Bitmap,
                    OldFileSize = old.Size,
                    NewFileSize = current.Size,
                });
                if ((old.Size == 0 || images.Old != null) && (current.Size == 0 || images.New != null))
                    return images;
            }

            return new Models.BinaryDiff
            {
                Repository = null,
                FilePath = query.Path,
                OldSize = old.Size,
                NewSize = current.Size,
                RemoteBytes = current.Data,
            };
        }

        public void IncrUnified()
        {
            UnifiedLines = _unifiedLines + 1;
            LoadContent();
        }

        public void DecrUnified()
        {
            UnifiedLines = Math.Max(4, _unifiedLines - 1);
            LoadContent();
        }

        public void OpenExternalMergeTool()
        {
            if (IsLocal)
                new Commands.DiffTool(_repo, _option).Open();
        }

        public void CheckSettings()
        {
            var pref = Preferences.Instance;
            if (!IsLocal)
            {
                if (_query.IgnoreWhitespace != pref.IgnoreWhitespaceChangesInDiff ||
                    _query.ContextLines != (pref.UseFullTextDiff ? 1000000 : UnifiedLines))
                    LoadRemote();
                else if (Content is TextDiffContext diff && diff.IsSideBySide() != pref.UseSideBySideDiff && !diff.Data.IsNewOrDeletedFile)
                    Content = diff.SwitchMode();
                return;
            }

            if (Content is TextDiffContext ctx)
            {
                if ((pref.UseFullTextDiff && _info.UnifiedLines != _entireFileLines) ||
                    (!pref.UseFullTextDiff && _info.UnifiedLines == _entireFileLines) ||
                    (pref.IgnoreWhitespaceChangesInDiff != _info.IgnoreWhitespace))
                {
                    LoadContent();
                    return;
                }

                if (ctx.IsSideBySide() != pref.UseSideBySideDiff && !ctx.Data.IsNewOrDeletedFile)
                    Content = ctx.SwitchMode();
            }
            else if (Content is Models.NoOrEOLChange)
            {
                if (pref.IgnoreWhitespaceChangesInDiff != _info.IgnoreWhitespace)
                    LoadContent();
            }
        }

        private void LoadContent()
        {
            if (!IsLocal)
            {
                LoadRemote();
                return;
            }

            if (_option.Path.EndsWith('/'))
            {
                OldMode = 0;
                NewMode = 160000;
                IsTextDiff = false;
                IsIgnoreWhitespaceVisible = false;
                Content = null;
                _info = null;
                return;
            }

            Task.Run(async () =>
            {
                var pref = Preferences.Instance;
                var numLines = pref.UseFullTextDiff ? _entireFileLines : _unifiedLines;
                var ignoreWhitespace = pref.IgnoreWhitespaceChangesInDiff;
                var ignoreCRAtEOL = pref.IgnoreCRAtEOLInDiff;

                var latest = await new Commands.Diff(_repo, _option, numLines, ignoreWhitespace, ignoreCRAtEOL)
                    .ReadAsync()
                    .ConfigureAwait(false);

                var info = new Info(_option, numLines, ignoreWhitespace, latest);
                if (_info != null && info.IsSame(_info))
                    return;

                _info = info;

                object rs = null;
                if (latest.TextDiff is { } textDiff)
                {
                    rs = textDiff;
                }
                else if (latest.LFSDiff is { } lfs)
                {
                    var imgDecoder = ImageSource.GetDecoder(_option.Path);
                    if (imgDecoder != Models.ImageDecoder.None)
                        rs = new LFSImageDiff(_repo, lfs, imgDecoder);
                    else
                        rs = lfs;
                }
                else if (latest.IsBinary)
                {
                    var imgDecoder = ImageSource.GetDecoder(_option.Path);
                    if (imgDecoder != Models.ImageDecoder.None)
                        rs = await CreateImageDiffAsync(imgDecoder).ConfigureAwait(false);
                    else
                        rs = await CreateBinaryDiffAsync().ConfigureAwait(false);
                }
                else if (latest.IsSubmoduleChange)
                {
                    rs = await CreateSubmoduleDiffAsync(latest.OldHash, latest.NewHash).ConfigureAwait(false);
                }
                else if (IsEmptyFileHash(latest.OldHash) || IsEmptyFileHash(latest.NewHash))
                {
                    rs = new Models.EmptyFile();
                }
                else
                {
                    rs = new Models.NoOrEOLChange();
                }

                Dispatcher.UIThread.Post(() =>
                {
                    OldMode = latest.OldMode;
                    NewMode = latest.NewMode;

                    if (rs is Models.TextDiff cur)
                    {
                        IsTextDiff = true;
                        IsIgnoreWhitespaceVisible = true;

                        if (Preferences.Instance.UseSideBySideDiff && !cur.IsNewOrDeletedFile)
                            Content = new TwoSideTextDiff(_option, cur, _content as TextDiffContext);
                        else
                            Content = new CombinedTextDiff(_option, cur, _content as TextDiffContext);
                    }
                    else
                    {
                        IsTextDiff = false;
                        IsIgnoreWhitespaceVisible = (rs is Models.NoOrEOLChange);
                        Content = rs;
                    }
                });
            });
        }

        private async Task<Models.ImageDiff> CreateImageDiffAsync(Models.ImageDecoder imgDecoder)
        {
            var oldPath = string.IsNullOrEmpty(_option.OrgPath) ? _option.Path : _option.OrgPath;
            var imgDiff = new Models.ImageDiff();
            var fullPath = Path.Combine(_repo, _option.Path);

            if (_option.Revisions.Count == 2) // Two revisions are specified, compare them
            {
                if (_option.Revisions[0].Equals("-R", StringComparison.Ordinal)) // `-R` means the old side is the working tree
                {
                    var oldImage = await ImageSource.FromFileAsync(fullPath, imgDecoder).ConfigureAwait(false);
                    imgDiff.Old = oldImage.Bitmap;
                    imgDiff.OldFileSize = oldImage.Size;
                }
                else
                {
                    var oldImage = await ImageSource.FromRevisionAsync(_repo, _option.Revisions[0], oldPath, imgDecoder).ConfigureAwait(false);
                    imgDiff.Old = oldImage.Bitmap;
                    imgDiff.OldFileSize = oldImage.Size;
                }

                if (string.IsNullOrEmpty(_option.Revisions[1])) // Empty string in the second revision means the new side is the working tree
                {
                    var newImage = await ImageSource.FromFileAsync(fullPath, imgDecoder).ConfigureAwait(false);
                    imgDiff.New = newImage.Bitmap;
                    imgDiff.NewFileSize = newImage.Size;
                }
                else
                {
                    var newImage = await ImageSource.FromRevisionAsync(_repo, _option.Revisions[1], _option.Path, imgDecoder).ConfigureAwait(false);
                    imgDiff.New = newImage.Bitmap;
                    imgDiff.NewFileSize = newImage.Size;
                }
            }
            else if (_option.IsUnstaged) // Unstaged change compared to staged or HEAD
            {
                if (!oldPath.Equals("/dev/null", StringComparison.Ordinal))
                {
                    var oldImage = await ImageSource.FromRevisionAsync(_repo, string.Empty, oldPath, imgDecoder).ConfigureAwait(false);
                    imgDiff.Old = oldImage.Bitmap;
                    imgDiff.OldFileSize = oldImage.Size;
                }

                var newImage = await ImageSource.FromFileAsync(fullPath, imgDecoder).ConfigureAwait(false);
                imgDiff.New = newImage.Bitmap;
                imgDiff.NewFileSize = newImage.Size;
            }
            else // Staged change compared to the last commit (HEAD)
            {
                var oldImage = await ImageSource.FromRevisionAsync(_repo, "HEAD", oldPath, imgDecoder).ConfigureAwait(false);
                imgDiff.Old = oldImage.Bitmap;
                imgDiff.OldFileSize = oldImage.Size;

                var newImage = await ImageSource.FromRevisionAsync(_repo, string.Empty, _option.Path, imgDecoder).ConfigureAwait(false);
                imgDiff.New = newImage.Bitmap;
                imgDiff.NewFileSize = newImage.Size;
            }

            return imgDiff;
        }

        private async Task<Models.BinaryDiff> CreateBinaryDiffAsync()
        {
            var oldPath = string.IsNullOrEmpty(_option.OrgPath) ? _option.Path : _option.OrgPath;
            var binaryDiff = new Models.BinaryDiff();
            var fullPath = Path.Combine(_repo, _option.Path);

            binaryDiff.Repository = _repo;
            binaryDiff.FilePath = _option.Path;

            if (_option.Revisions.Count == 2) // Two revisions are specified, compare them
            {
                if (_option.Revisions[0].Equals("-R", StringComparison.Ordinal)) // `-R` means the old side is the working tree
                    binaryDiff.OldSize = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
                else
                    binaryDiff.OldSize = await new Commands.QueryFileSize(_repo, oldPath, _option.Revisions[0]).GetResultAsync().ConfigureAwait(false);

                if (string.IsNullOrEmpty(_option.Revisions[1])) // Empty string in the second revision means the new side is the working tree
                {
                    binaryDiff.NewSize = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
                    binaryDiff.NewRevision = null;
                }
                else
                {
                    binaryDiff.NewSize = await new Commands.QueryFileSize(_repo, _option.Path, _option.Revisions[1]).GetResultAsync().ConfigureAwait(false);
                    binaryDiff.NewRevision = _option.Revisions[1];
                }
            }
            else if (_option.IsUnstaged) // Unstaged change compared to staged or HEAD
            {
                if (!oldPath.Equals("/dev/null", StringComparison.Ordinal))
                    binaryDiff.OldSize = await new Commands.QueryFileSize(_repo, oldPath, string.Empty).GetResultAsync().ConfigureAwait(false);

                binaryDiff.NewSize = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
                binaryDiff.NewRevision = null;
            }
            else // Staged change compared to the last commit (HEAD)
            {
                binaryDiff.OldSize = await new Commands.QueryFileSize(_repo, oldPath, "HEAD").GetResultAsync().ConfigureAwait(false);
                binaryDiff.NewSize = await new Commands.QueryFileSize(_repo, _option.Path, string.Empty).GetResultAsync().ConfigureAwait(false);
                binaryDiff.NewRevision = string.Empty;
            }

            return binaryDiff;
        }

        private async Task<Models.SubmoduleDiff> CreateSubmoduleDiffAsync(string oldRevision, string newRevision)
        {
            var submoduleDiff = new Models.SubmoduleDiff();
            var submoduleRoot = $"{_repo}/{_option.Path}".Replace('\\', '/').TrimEnd('/');
            submoduleDiff.FullPath = submoduleRoot;

            if (IsNonZeroHash(oldRevision))
                submoduleDiff.Old = await new Commands.QuerySubmoduleRevision(submoduleRoot, oldRevision)
                    .GetResultAsync()
                    .ConfigureAwait(false);

            if (IsNonZeroHash(newRevision))
                submoduleDiff.New = await new Commands.QuerySubmoduleRevision(submoduleRoot, newRevision)
                    .GetResultAsync()
                    .ConfigureAwait(false);

            return submoduleDiff;
        }

        private bool IsNonZeroHash(string hash)
        {
            for (int i = 0; i < hash.Length; i++)
            {
                if (hash[i] != '0')
                    return true;
            }

            return false;
        }

        private bool IsEmptyFileHash(string hash)
        {
            if (string.IsNullOrEmpty(hash))
                return false;

            if (hash.Length == 40)
                return hash.Equals(Models.EmptyFile.SHA1, StringComparison.Ordinal);

            if (hash.Length == 64)
                return hash.Equals(Models.EmptyFile.SHA256, StringComparison.Ordinal);

            return false;
        }

        private class Info
        {
            public string Argument { get; }
            public int UnifiedLines { get; }
            public bool IgnoreWhitespace { get; }
            public string OldHash { get; }
            public string NewHash { get; }

            public Info(Models.DiffOption option, int unifiedLines, bool ignoreWhitespace, Models.DiffResult result)
            {
                Argument = option.ToString();
                UnifiedLines = unifiedLines;
                IgnoreWhitespace = ignoreWhitespace;
                OldHash = result.OldHash;
                NewHash = result.NewHash;
            }

            public bool IsSame(Info other)
            {
                return Argument.Equals(other.Argument, StringComparison.Ordinal) &&
                    UnifiedLines == other.UnifiedLines &&
                    IgnoreWhitespace == other.IgnoreWhitespace &&
                    OldHash.Equals(other.OldHash, StringComparison.Ordinal) &&
                    NewHash.Equals(other.NewHash, StringComparison.Ordinal);
            }
        }

        private readonly RemoteRepository _remote;
        private readonly Repository _workspace;
        private Contracts.Query _stageRequest;
        private Contracts.Query _query;
        private int _remoteVersion;
        private readonly int _entireFileLines = 999999999;
        private readonly string _repo;
        private readonly Models.DiffOption _option = null;
        private int _oldMode = 0;
        private int _newMode = 0;
        private int _unifiedLines = 4;
        private bool _isTextDiff = false;
        private bool _isIgnoreWhitespaceVisible = true;
        private object _content = null;
        private Info _info = null;
    }
}
