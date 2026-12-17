using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Collections;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;

using SourceGit.Contracts;
using SourceGit.RemoteClient;

namespace SourceGit.ViewModels
{
    public record RemoteFile(Change Change, bool Staged, string Label);

    public partial class RemoteRepository : ObservableObject
    {
        [ObservableProperty] public partial string Host { get; set; }
        [ObservableProperty] public partial string Root { get; set; }
        [ObservableProperty] public partial bool Install { get; set; }
        [ObservableProperty] public partial bool AllowWrites { get; set; }
        [ObservableProperty] public partial bool AllowNetwork { get; set; }
        [ObservableProperty] public partial bool Connected { get; private set; }
        [ObservableProperty] public partial bool ConnectingOrConnected { get; private set; }
        [ObservableProperty] public partial bool Busy { get; private set; }
        [ObservableProperty] public partial bool Writing { get; private set; }
        [ObservableProperty] public partial string Location { get; private set; }
        [ObservableProperty] public partial string Error { get; private set; }
        [ObservableProperty] public partial string Branch { get; private set; }
        [ObservableProperty] public partial string Subtitle { get; private set; }
        [ObservableProperty] public partial string Preview { get; private set; }
        [ObservableProperty] public partial bool History { get; private set; }
        [ObservableProperty] public partial bool CanSwap { get; private set; }
        [ObservableProperty] public partial bool CanWrite { get; private set; }
        [ObservableProperty] public partial bool CanStage { get; private set; }
        [ObservableProperty] public partial bool CanCommit { get; private set; }
        [ObservableProperty] public partial bool CanBlame { get; private set; }
        [ObservableProperty] public partial string StageLabel { get; private set; }
        [ObservableProperty] public partial bool HasMore { get; private set; }
        [ObservableProperty] public partial string Search { get; set; }
        [ObservableProperty] public partial string Message { get; set; }
        [ObservableProperty] public partial bool Amend { get; set; }
        [ObservableProperty] public partial string[] Actions { get; private set; }
        [ObservableProperty] public partial string Action { get; set; }
        [ObservableProperty] public partial string[] Targets { get; private set; }
        [ObservableProperty] public partial string Target { get; set; }
        [ObservableProperty] public partial bool NewName { get; private set; }
        [ObservableProperty] public partial bool HasTargets { get; private set; }
        [ObservableProperty] public partial List<RemoteFile> Files { get; private set; }
        [ObservableProperty] public partial RemoteFile SelectedFile { get; set; }
        [ObservableProperty] public partial string[] Hunks { get; private set; }
        [ObservableProperty] public partial int SelectedHunk { get; set; }
        [ObservableProperty] public partial bool HasHunks { get; private set; }
        [ObservableProperty] public partial string Details { get; private set; }

        [ObservableProperty] public partial string References { get; private set; }
        public Revision CompareBase { get; set; }

        public AvaloniaList<Revision> Commits { get; } = [];
        public AvaloniaList<Revision> Selection { get; } = [];

        public RemoteRepository(RepositoryNode node)
        {
            _node = node;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += (_, _) => Invalidate();
            Selection.CollectionChanged += (_, _) =>
            {
                if (!History || !Connected || _changingSelection)
                    return;
                var version = ++_version;
                Dispatcher.UIThread.Post(() =>
                {
                    if (version == _version && Connected && History)
                        _ = ReadAsync(CompareAsync);
                });
            };
        }

        public void Connect() => Start(false);

        public void Detect() => Start(true);

        private async void Start(bool detectOnly)
        {
            if (ConnectingOrConnected || Busy || _closed)
                return;

            if (string.IsNullOrWhiteSpace(Host) || (!detectOnly && Root?.StartsWith('/') != true))
            {
                Error = App.Text("RemoteSSH.Invalid");
                return;
            }

            if (!string.IsNullOrWhiteSpace(Port) && (!int.TryParse(Port, out var port) || port is < 1 or > 65535))
            {
                Error = App.Text("RemoteSSH.InvalidPort");
                return;
            }

            if (!detectOnly && _previous != (Host, Port, Root))
            {
                Message = Search = null;
                Amend = false;
                _previous = (Host, Port, Root);
            }
            ConnectingOrConnected = true;
            _lifetime = new CancellationTokenSource();
            var lifetime = _lifetime;
            await RunAsync(async () =>
            {
                var remote = await OpenSSHAsync(detectOnly, lifetime.Token);
                if (remote == null)
                    return;
                if (_lifetime != lifetime)
                {
                    await remote.DisposeAsync();
                    return;
                }
                _session = remote;
                remote.Changed += () => Dispatcher.UIThread.Post(() =>
                {
                    if (remote == _session)
                        Invalidate();
                });
                remote.Disconnected += message => Dispatcher.UIThread.Post(() =>
                {
                    if (remote == _session)
                    {
                        Stop();
                        Error = message + UnknownOperation();
                    }
                });

                var repo = await remote.CallAsync("repo.open", new Query
                {
                    Path = Root,
                    Write = AllowWrites,
                    Network = AllowWrites && AllowNetwork,
                }, lifetime.Token);
                lifetime.Token.ThrowIfCancellationRequested();
                _repoId = repo.RepoId;
                Location = $"{HostLabel}   ·   {repo.Root}";
                _node.Name = $"SSH · {Host} / {repo.Root.Split('/').Last()}";
                if (_unresolved != null)
                    await CheckResultAsync();

                Connected = true;
                await SaveConnectionAsync(lifetime.Token);
                lifetime.Token.ThrowIfCancellationRequested();
                CanWrite = repo.Capabilities.Contains("write") && _unresolved == null;
                Update(repo);
                _timer.Start();
                if (repo.Changes.Count == 0)
                    await LoadHistoryAsync(false);
                else
                    ShowWorking();
            });
            if (!Connected && lifetime == _lifetime)
                Stop();
            _pendingPassword = null;
        }

        public void Disconnect()
        {
            if (!Writing)
                Stop();
        }

        public void Close()
        {
            _closed = true;
            Password = null;
            Stop();
        }

        private void Stop()
        {
            _pendingPassword = null;
            if (Connected)
                AllowWrites = AllowNetwork = false;
            _timer.Stop();
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            var session = _session;
            _session = null;
            if (session != null)
                _ = session.DisposeAsync();
            _version++;
            _dirty = false;
            Connected = ConnectingOrConnected = CanWrite = History = false;
            Location = null;
            _node.Name = "Remote SSH";
            _repoId = null;
            _info = null;
            CompareBase = null;
            Details = References = null;
            SelectedFile = null;
            Action = Target = null;
            Actions = Targets = null;
            Selection.Clear();
            Commits.Clear();
            Files = null;
            Preview = null;
        }

        private void Invalidate()
        {
            if (!Connected)
                return;
            if (Busy)
                _dirty = true;
            else
                _ = RunAsync(() => RefreshAsync(false), false);
        }

        public void Refresh()
        {
            if (Connected && !Busy)
                _ = RunAsync(() => RefreshAsync(true));
        }

        private async Task RefreshAsync(bool force)
        {
            var info = await CallAsync("repo.refresh", new Query());
            if (_unresolved != null)
            {
                await CheckResultAsync();
                CanWrite = _unresolved == null && AllowWrites;
            }
            var refreshHistory = force || info.Head != _info.Head || !info.Branches.SequenceEqual(_info.Branches);
            Update(info);
            if (!History)
                ShowWorking();
            else if (refreshHistory)
                await LoadHistoryAsync(false);
        }

        private void Update(Reply info)
        {
            _info = info;
            References = string.Join('\n', info.Branches.Concat(info.Tags).Concat(info.Stashes).Concat(info.Remotes));
            var access = App.Text(CanWrite ? "RemoteSSH.Writable" : "RemoteSSH.ReadOnly");
            Branch = $"{info.Branch}   ·   {info.State}   ·   {access}";
            List<string> actions = [];
            if (info.State == "ready")
            {
                actions.AddRange(["switch", "branch", "tag", "merge", "rebase", "cherry-pick", "revert", "stash", "stash-apply", "stash-pop"]);
                if (AllowNetwork)
                    actions.AddRange(["fetch", "pull", "push"]);
            }
            else if (info.State != "bisect")
            {
                actions.AddRange(["continue", "abort"]);
                if (info.State != "merge")
                    actions.Add("skip");
            }
            if (Actions == null || !Actions.SequenceEqual(actions))
            {
                Actions = actions.ToArray();
                Action = Actions.FirstOrDefault();
            }
            UpdateTargets();
        }

        partial void OnActionChanged(string value) => UpdateTargets();

        private void UpdateTargets()
        {
            if (_info == null)
                return;
            NewName = Action is "branch" or "tag";
            string[] targets = Action switch
            {
                "switch" => _info.Branches.Where(x => x.StartsWith("refs/heads/", StringComparison.Ordinal)).Select(x => x[11..]).ToArray(),
                "merge" or "rebase" => [.. _info.Branches, .. _info.Tags],
                "cherry-pick" or "revert" => Selection.Select(x => x.Oid).ToArray(),
                "stash-pop" or "stash-apply" => _info.Stashes,
                "fetch" or "pull" or "push" => _info.Remotes,
                _ => [],
            };
            HasTargets = Action is "switch" or "merge" or "rebase" or "cherry-pick" or "revert" or "stash-pop" or "stash-apply" or "fetch" or "pull" or "push";
            if (Targets == null || !Targets.SequenceEqual(targets))
            {
                var previous = Target;
                Targets = targets;
                Target = targets.Contains(previous) ? previous : targets.FirstOrDefault();
            }
        }

        public void ShowWorking()
        {
            _version++;
            History = CanSwap = false;
            CanCommit = CanWrite;
            _comparison = null;
            Details = null;
            var changes = _info.Changes;
            Subtitle = App.Text("RemoteSSH.Changes", changes.Count);
            var files = changes.Where(x => x.IsUnstaged).Select(x => new RemoteFile(x, false, App.Text("WorkingCopy.Unstaged") + "   " + x.Label))
                .Concat(changes.Where(x => x.IsStaged).Select(x => new RemoteFile(x, true, App.Text("WorkingCopy.Staged") + "   " + x.Label)));
            DisplayFiles(files.ToList());
        }

        public void ShowHistory() => _ = RunAsync(() => LoadHistoryAsync(false));
        public void LoadMore() => _ = RunAsync(() => LoadHistoryAsync(true));

        private async Task LoadHistoryAsync(bool append)
        {
            var page = await CallAsync("history.page", new Query { Offset = append ? Commits.Count : 0, Search = Search });
            History = true;
            CanCommit = CanStage = CanBlame = false;
            HasMore = page.More;
            if (!append)
            {
                _changingSelection = true;
                var previous = Selection.ToArray();
                Selection.Clear();
                Commits.Clear();
                Commits.AddRange(page.Commits);
                Selection.AddRange(Commits.Where(x => previous.Any(p => p.Oid == x.Oid)));
                if (Selection.Count == 0 && Commits.Count > 0)
                    Selection.Add(Commits[0]);
                _changingSelection = false;
                await CompareAsync();
            }
            else
            {
                Commits.AddRange(page.Commits);
            }
        }

        private async Task CompareAsync()
        {
            UpdateTargets();
            var sorted = Selection.OrderBy(x => Commits.IndexOf(x)).ToList();
            CanSwap = sorted.Count > 1;
            if (sorted.Count == 0)
            {
                Subtitle = Details = null;
                DisplayFiles([]);
                return;
            }

            var latest = sorted[0];
            var oldest = sorted[^1];
            string left = CanSwap ? oldest.Oid : latest.Parents.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            await CompareAsync(new Query { Left = left, Right = latest.Oid }, !CanSwap);
        }

        public void CompareWithBase(Revision revision)
        {
            if (!History || CompareBase == null || revision == null)
                return;
            CanSwap = true;
            _ = ReadAsync(() => CompareAsync(new Query { Left = CompareBase.Oid, Right = revision.Oid }, false));
        }

        public void Swap()
        {
            var query = _comparison;
            if (query?.Left != null)
                _ = ReadAsync(() => CompareAsync(new Query { Left = query.Right, Right = query.Left }, false));
        }

        private async Task CompareAsync(Query query, bool detail)
        {
            _comparison = query;
            DisplayFiles([]);
            var version = ++_version;
            Subtitle = query.Left == null ? query.Right[..10] : $"{query.Left[..10]}  →  {query.Right[..10]}";
            Details = null;
            if (detail)
            {
                var info = await CallAsync("history.detail", query);
                if (version != _version)
                    return;
                Details = info.Text;
            }
            var diff = await CallAsync("history.compare", query);
            if (version == _version)
                DisplayFiles(diff.Changes.Select(x => new RemoteFile(x, false, x.Label)).ToList());
        }

        private void DisplayFiles(List<RemoteFile> files)
        {
            var selected = SelectedFile;

            _changingFile = true;
            Files = files;
            SelectedFile = files.Find(x => x.Change.Path == selected?.Change.Path && x.Staged == selected.Staged) ?? files.FirstOrDefault();
            _changingFile = false;
            PreviewFile(selected != null && selected.Change.Path == SelectedFile?.Change.Path && selected.Staged == SelectedFile.Staged);
        }

        partial void OnSelectedFileChanged(RemoteFile value)
        {
            if (!_changingFile)
                PreviewFile();
        }

        private void PreviewFile(bool keepSelection = false)
        {
            var version = ++_version;
            var file = SelectedFile;
            CanStage = HasHunks = false;
            CanBlame = file != null && !History && file.Change.Worktree != "?";
            if (!keepSelection)
            {
                _expected = null;
                _hunkChoice = 0;
                Preview = "";
            }
            if (file == null || !Connected)
            {
                Preview = Details ?? "";
                return;
            }

            _ = ReadAsync(async () =>
            {
                var q = (_comparison ?? new Query()) with { Path = file.Change.Path, Staged = file.Staged };
                var result = await CallAsync("diff.open", q);
                if (version != _version)
                    return;
                Preview = result.Text;
                if (_hunkChoice != 0 && _expected != result.Fingerprint)
                    _hunkChoice = -1;
                _expected = result.Fingerprint;
                StageLabel = file.Change.IsUnmerged ? App.Text("RemoteSSH.Resolve") :
                    App.Text(file.Staged ? "WorkingCopy.Staged.Unstage" : "WorkingCopy.Unstaged.Stage");
                var hunks = result.Text.Split('\n').Where(x => x.StartsWith("@@ ", StringComparison.Ordinal)).ToArray();
                var allowHunks = !file.Change.IsUnmerged && file.Change.OriginalPath == null &&
                    (file.Staged ? file.Change.Index : file.Change.Worktree) == "M" && hunks.Length > 0;

                // Rebinding ComboBox.ItemsSource can publish transient SelectedIndex changes.
                // Preserve the reviewed choice separately, including an invalidated selection.
                _changingHunks = true;
                HasHunks = CanWrite && !History && (allowHunks || _hunkChoice < 0);
                Hunks = allowHunks ? [App.Text("RemoteSSH.Whole"), .. hunks] : [App.Text("RemoteSSH.Whole")];
                SelectedHunk = _hunkChoice;
                _changingHunks = false;
                CanStage = CanWrite && !History && _hunkChoice >= 0;
                if (_hunkChoice < 0)
                    Error = App.Text("RemoteSSH.HunkChanged");
            });
        }

        partial void OnSelectedHunkChanged(int value)
        {
            if (_changingHunks || !HasHunks || History || !CanWrite || _expected == null)
                return;
            _hunkChoice = value;
            CanStage = value >= 0;
            if (CanStage && Error == App.Text("RemoteSSH.HunkChanged"))
                Error = "";
        }

        public void Blame()
        {
            var version = ++_version;
            CanStage = HasHunks = false;
            _ = ReadAsync(async () =>
            {
                var reply = await CallAsync("history.blame", new Query { Path = SelectedFile.Change.Path });
                if (version == _version)
                    Preview = reply.Text;
            });
        }

        public void Diff() => PreviewFile(true);

        public void Stage()
        {
            if (CanStage && SelectedFile != null)
                Write(new Query
                {
                    Action = SelectedFile.Staged ? "unstage" : "stage",
                    Path = SelectedFile.Change.Path,
                    Hunk = _hunkChoice > 0 ? _hunkChoice - 1 : null,
                    Expected = _expected,
                });
        }

        public void Commit() => Write(new Query { Action = Amend ? "amend" : "commit", Message = Message });

        public void Execute()
        {
            var target = Action is "stash-pop" or "stash-apply" ? Target?.Split(' ')[0] : Target;
            Write(new Query { Action = Action, Target = target });
        }

        private void Write(Query request)
        {
            if (!CanWrite || Busy || !Connected)
                return;
            _ = RunAsync(async () =>
            {
                var plan = await CallAsync("working.plan", request with
                {
                    OperationId = Guid.NewGuid().ToString(),
                    Expected = request.Expected ?? _info.Fingerprint,
                });
                var session = _session;
                if (!await App.AskConfirmAsync(Location + "\n\n" + plan.Text) || session != _session)
                    return;
                Writing = true;
                _unresolved = (Host, Port, Root, plan.OperationId);
                try
                {
                    await CallAsync("working.apply", new Query { Ticket = plan.Ticket, OperationId = plan.OperationId });
                    _unresolved = null;
                    if (request.Action is "commit" or "amend")
                    {
                        Message = "";
                        Amend = false;
                    }
                }
                catch (RepositoryException e)
                {
                    Error = e.Message;
                    if (e.Code is -32010 or -32013 or -32020)
                        _unresolved = null;
                }
                finally
                {
                    Writing = false;
                    _dirty = true;
                }
            });
        }

        private string UnknownOperation() => _unresolved is { } pending ? "\n" + App.Text("RemoteSSH.Pending", pending.Id) : "";

        private async Task CheckResultAsync()
        {
            var pending = _unresolved.Value;
            if (pending.Host != Host || pending.Port != Port || pending.Path != Root)
            {
                Error = App.Text("RemoteSSH.Pending", pending.Id);
                return;
            }
            var result = await CallAsync("operation.status", new Query { OperationId = pending.Id });
            if (result.State is "succeeded" or "failed")
            {
                _unresolved = null;
                Error = $"{pending.Id} · {result.State}";
            }
            else
            {
                Error = App.Text("RemoteSSH.Pending", pending.Id);
            }
        }

        private async Task<Reply> CallAsync(string method, Query query)
        {
            var session = _session;
            var reply = await session.CallAsync(method, query with { RepoId = _repoId }, _lifetime.Token);
            if (session != _session)
                throw new OperationCanceledException();
            return reply;
        }

        private async Task ReadAsync(Func<Task> action)
        {
            var lifetime = _lifetime;
            try
            {
                await action();
            }
            catch (Exception e)
            {
                if (lifetime == _lifetime && !_closed)
                {
                    if (e is RepositoryException { Code: -32001 })
                        Stop();
                    Error = e.Message + UnknownOperation();
                }
            }
        }

        private async Task RunAsync(Func<Task> action, bool clear = true)
        {
            if (Busy || _closed)
                return;
            Busy = true;
            if (clear)
                Error = "";
            try
            {
                await ReadAsync(action);
            }
            finally
            {
                Busy = false;
                if (Connected && _dirty)
                {
                    _dirty = false;
                    Invalidate();
                }
            }
        }

        private readonly RepositoryNode _node;
        private readonly DispatcherTimer _timer;
        private CancellationTokenSource _lifetime;
        private RemoteSession _session;
        private Reply _info;
        private Query _comparison;
        private string _repoId;
        private string _expected;
        private int _version;
        private bool _closed;
        private bool _dirty;
        private bool _changingSelection;
        private bool _changingFile;
        private bool _changingHunks;
        private int _hunkChoice;
        private (string Host, string Port, string Path) _previous;
        private (string Host, string Port, string Path, string Id)? _unresolved;
    }
}
