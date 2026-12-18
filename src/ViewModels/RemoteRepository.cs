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
        [ObservableProperty] public partial Repository Workspace { get; private set; }
        [ObservableProperty] public partial bool HasMore { get; private set; }
        [ObservableProperty] public partial bool CanWrite { get; private set; }
        [ObservableProperty] public partial bool CanSync { get; private set; }
        [ObservableProperty] public partial string Access { get; private set; }
        [ObservableProperty] public partial string State { get; private set; }
        [ObservableProperty] public partial bool InProgress { get; private set; }
        [ObservableProperty] public partial bool CanSkip { get; private set; }
        [ObservableProperty] public partial string Action { get; private set; }
        [ObservableProperty] public partial string Target { get; set; }
        [ObservableProperty] public partial string[] Targets { get; private set; }
        [ObservableProperty] public partial bool NewName { get; private set; }

        public Models.Commit CompareBase { get; set; }

        public string DiagnosticsText => _diagnostics.Snapshot();
        public AvaloniaList<RemoteServer> Servers => _launcher.RemoteServers;

        public RemoteRepository(RepositoryNode node, Launcher launcher)
        {
            _launcher = launcher;
            _node = node;
            Profiles.CollectionChanged += OnProfilesChanged;
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            _timer.Tick += (_, _) => Invalidate();
        }

        public void Connect() => Start(false);

        public void Detect() => Start(true);

        private async void Start(bool detectOnly)
        {
            if (ConnectingOrConnected || Busy || _closed)
                return;

            if (string.IsNullOrWhiteSpace(Host))
            {
                Error = App.Text("RemoteSSH.Invalid");
                return;
            }

            if (!string.IsNullOrWhiteSpace(Port) && (!int.TryParse(Port, out var port) || port is < 1 or > 65535))
            {
                Error = App.Text("RemoteSSH.InvalidPort");
                return;
            }

            _diagnostics = new SshDiagnostics();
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
                var server = new RemoteServer(Host.Trim(), Port?.Trim() ?? "", remote, _diagnostics);
                var token = lifetime.Token;
                Servers.Add(server);
                AttachServer(server);
                await SaveConnectionAsync(token);
                token.ThrowIfCancellationRequested();
                await ListFoldersAsync(null);
            });
            if (!HasServer && lifetime == _lifetime)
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
            Profiles.CollectionChanged -= OnProfilesChanged;
            Password = null;
            Stop();
        }

        private void Stop()
        {
            _pendingPassword = null;
            if (HasServer)
                AllowWrites = AllowNetwork = false;
            _timer.Stop();
            _lifetime?.Cancel();
            _lifetime?.Dispose();
            _lifetime = null;
            var session = _session;
            _session = null;
            if (session != null)
            {
                session.Changed -= OnRepositoryChanged;
                session.Disconnected -= OnServerDisconnected;
                if (session.Release(_repoId))
                    Servers.Remove(session);
            }
            HasServer = false;
            Folders.Clear();
            Root = _directory = Parent = null;
            SelectedFolder = null;
            IsRepository = MoreFolders = false;
            if (Workspace != null)
            {
                _draft = Workspace.WorkingCopy.CommitMessage;
                OwnerPage?.CancelPopup();
            }
            Workspace = null;
            _historyVersion++;
            _dirty = false;
            Connected = ConnectingOrConnected = CanWrite = CanSync = HasMore = false;
            Location = null;
            _node.Name = "Remote SSH";
            _repoId = null;
            _info = null;
            CompareBase = null;
            CancelAction();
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
            else if (Browsing)
                Browse();
        }

        private async Task RefreshAsync(bool force)
        {
            var info = await CallAsync("repo.refresh", new Query());
            if (_unresolved != null)
            {
                await CheckResultAsync();
                CanWrite = _unresolved == null && AllowWrites;
            }
            var refreshHistory = force || info.Head != _info.Head || info.Branch != _info.Branch ||
                !info.References.SequenceEqual(_info.References) || !info.StashEntries.SequenceEqual(_info.StashEntries);
            Update(info);
            if (refreshHistory)
                await LoadHistoryAsync(false);
        }

        private void Update(Reply info)
        {
            var refreshRefs = _info == null || info.Branch != _info.Branch || info.Head != _info.Head ||
                !info.References.SequenceEqual(_info.References) || !info.Remotes.SequenceEqual(_info.Remotes);
            var refreshStashes = _info == null || !info.StashEntries.SequenceEqual(_info.StashEntries);
            var refreshModules = _info == null || !info.Submodules.SequenceEqual(_info.Submodules);
            var refreshWorktrees = _info == null || !info.Worktrees.SequenceEqual(_info.Worktrees);
            _info = info;
            Access = App.Text(CanWrite ? "RemoteSSH.Writable" : "RemoteSSH.ReadOnly");
            State = info.State;
            CanSync = CanWrite && AllowNetwork && info.Remotes.Length > 0 && State == "ready";
            InProgress = State is not ("ready" or "bisect");
            CanSkip = InProgress && State != "merge";
            Workspace.UpdateRemote(info, refreshRefs, refreshStashes, refreshModules, refreshWorktrees);
        }

        public void ShowHistory() => _ = ReadAsync(() => LoadHistoryAsync(false));
        public void LoadMore() => _ = ReadAsync(() => LoadHistoryAsync(true));

        private async Task LoadHistoryAsync(bool append)
        {
            var histories = Workspace?.Histories;
            if (histories == null || (append && histories.IsLoading))
                return;

            var version = ++_historyVersion;
            histories.IsLoading = true;
            try
            {
                var result = await CallAsync("history.page", new Query
                {
                    DateOrder = !histories.EnableTopoOrder,
                    FirstParent = histories.HasShowFlag(Models.HistoryShowFlags.FirstParentOnly),
                    Simplify = histories.HasShowFlag(Models.HistoryShowFlags.SimplifyByDecoration),
                    Reflog = !Workspace.FocusOnCurrentBranch && histories.HasShowFlag(Models.HistoryShowFlags.Reflog),
                    Tips = FilteredTips(),
                    Offset = append ? histories.Commits.Count : 0,
                    Right = Workspace.FocusOnCurrentBranch && _info.Head != "(initial)" ? _info.Head : null,
                });
                if (version != _historyVersion)
                    return;

                HasMore = result.More;
                var commits = result.Commits.ConvertAll(ToCommit);
                if (append)
                    commits.InsertRange(0, histories.Commits);
                Repository.MarkMergedCommits(commits);
                histories.Commits = commits;
                if (histories.SelectedCommits.Count == 0 && histories.Commits.Count > 0)
                    histories.SelectedCommits = [histories.Commits[0]];
            }
            finally
            {
                if (version == _historyVersion)
                    histories.IsLoading = false;
            }
        }

        private string[] FilteredTips()
        {
            var filters = Workspace.UIStates.HistoryFilters;
            if (Workspace.FocusOnCurrentBranch || filters.Count == 0)
                return null;

            bool Matches(string name, Models.HistoryFilter filter) => filter.Type switch
            {
                Models.FilterType.LocalBranchFolder or Models.FilterType.RemoteBranchFolder =>
                    name.StartsWith(filter.Pattern + "/", StringComparison.Ordinal),
                Models.FilterType.Tag => name == "refs/tags/" + filter.Pattern,
                _ => name == filter.Pattern,
            };

            var include = filters[0].Mode == Models.FilterMode.Included;
            return _info.References.Where(r => filters.Any(f => Matches(r.Name, f)) == include)
                .Select(r => r.Oid).Distinct().ToArray();
        }

        internal static Models.Commit ToCommit(Revision revision)
        {
            var commit = new Models.Commit
            {
                SHA = revision.Oid,
                Subject = revision.Subject,
                Author = Models.User.FindOrAdd($"{revision.Author}±{revision.Email}"),
                Committer = Models.User.FindOrAdd($"{revision.Committer}±{revision.CommitterEmail}"),
                AuthorTime = revision.AuthorTime,
                CommitterTime = revision.CommitterTime,
            };
            commit.ParseParents(revision.Parents);
            commit.ParseDecorators(revision.Refs);
            return commit;
        }

        internal async Task<Models.Commit> GetCommitAsync(string sha)
        {
            Models.Commit commit = null;
            await ReadAsync(async () =>
            {
                var page = await CallAsync("history.page", new Query { Action = "sha", Search = sha });
                if (page.Commits.Count > 0)
                    commit = ToCommit(page.Commits[0]);
            });
            return commit;
        }

        internal async Task<Models.RevisionSubmodule> GetModuleRevisionAsync(string path, string revision)
        {
            if (string.IsNullOrEmpty(revision) || revision.All(c => c == '0'))
                return null;
            var dirty = revision.EndsWith("-dirty", StringComparison.Ordinal);
            var sha = dirty ? revision[..^6] : revision;
            var result = await CallAsync("submodule.revision", new Query { Module = path, Right = sha, Action = dirty ? "dirty" : null });
            return result.Commits.Count == 0 ? new Models.RevisionSubmodule(sha) :
                new Models.RevisionSubmodule(ToCommit(result.Commits[0]), result.Text, result.UncommittedChanges);
        }

        internal async Task<List<Models.Change>> CompareAsync(string left, string right, string module = null)
        {
            var result = await CallAsync("history.compare", new Query { Left = left, Right = right, Module = module });
            return result.Changes.ConvertAll(Repository.ToChange);
        }

        public void RequestAction(string action, string target = null)
        {
            if (!CanWrite || !Connected || Busy)
                return;
            if (action is "fetch" or "pull" or "push")
            {
                if (!CanSync)
                    return;
                if (target == null && _info.Remotes.Length == 1)
                    target = _info.Remotes[0];
            }
            if (target == null && action is "branch" or "tag" or "fetch" or "pull" or "push")
            {
                NewName = action is "branch" or "tag";
                Targets = NewName ? [] : _info.Remotes;
                Target = Targets.FirstOrDefault();
                Action = action;
                return;
            }
            Write(new Query { Action = action, Target = target });
        }

        public void Execute()
        {
            if (Action == null || string.IsNullOrWhiteSpace(Target))
                return;
            Write(new Query { Action = Action, Target = Target });
            CancelAction();
        }

        public void CancelAction()
        {
            Action = Target = null;
            Targets = null;
        }

        internal void StageFiles(List<Models.Change> changes, bool unstage)
        {
            if (!Connected || !CanWrite || changes.Count == 0)
                return;
            if (changes.Count == 1 && Workspace.WorkingCopy.DetailContext is DiffContext diff && diff.Matches(changes[0].Path, unstage))
                diff.StageRemote();
            else
                Write(new Query { Action = unstage ? "unstage" : "stage", Paths = changes.Select(x => x.Path).ToArray() });
        }

        internal void Write(Query request) => _ = WriteAsync(request);

        internal async Task<bool> WriteAsync(Query request)
        {
            if (!CanWrite || Busy || !Connected)
                return false;
            bool succeeded = false;
            await RunAsync(async () =>
            {
                var plan = await CallAsync("working.plan", request with
                {
                    OperationId = Guid.NewGuid().ToString(),
                    Expected = request.Paths == null ? request.Expected ?? _info.Fingerprint : null,
                });
                var session = _session;
                if (!await App.AskConfirmAsync(Location + "\n\n" + plan.Text) || session != _session)
                    return;
                Writing = true;
                _unresolved = (session.Host, session.Port, Root, plan.OperationId);
                try
                {
                    await CallAsync("working.apply", new Query { Ticket = plan.Ticket, OperationId = plan.OperationId });
                    _unresolved = null;
                    succeeded = true;
                    if (request.Action is "commit" or "amend")
                    {
                        Workspace.WorkingCopy.UseAmend = false;
                        Workspace.WorkingCopy.CommitMessage = string.Empty;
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
            return succeeded;
        }

        private string UnknownOperation() => _unresolved is { } pending ? "\n" + App.Text("RemoteSSH.Pending", pending.Id) : "";

        private async Task CheckResultAsync()
        {
            var pending = _unresolved.Value;
            if (pending.Host != _session.Host || pending.Port != _session.Port || pending.Path != Root)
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

        internal async Task<Reply> CallAsync(string method, Query query)
        {
            var session = _session ?? throw new OperationCanceledException();
            var lifetime = _lifetime;
            var reply = await session.CallAsync(method, query with { RepoId = _repoId });
            if (lifetime != _lifetime)
            {
                if (method == "repo.open" && reply.RepoId != null)
                    await session.CloseRepositoryAsync(reply.RepoId);
                throw new OperationCanceledException();
            }
            return reply;
        }

        internal async Task ReadAsync(Func<Task> action)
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
                    _diagnostics.Failure(e);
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
        private readonly Launcher _launcher;
        private RemoteServer _session;
        private SshDiagnostics _diagnostics = new();
        private Reply _info;
        private string _repoId;
        private string _draft;
        private int _historyVersion;
        private bool _closed;
        private bool _dirty;
        private (string Host, string Port, string Path) _previous;
        private (string Host, string Port, string Path, string Id)? _unresolved;
    }
}
