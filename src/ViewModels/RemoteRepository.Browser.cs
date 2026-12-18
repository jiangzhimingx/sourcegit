using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;

using SourceGit.Contracts;

namespace SourceGit.ViewModels
{
    public partial class RemoteRepository
    {
        [ObservableProperty, NotifyPropertyChangedFor(nameof(Browsing))]
        public partial bool HasServer { get; private set; }

        [ObservableProperty] public partial string Parent { get; private set; }
        [ObservableProperty] public partial RemoteFolder SelectedFolder { get; set; }
        [ObservableProperty] public partial bool IsRepository { get; private set; }
        [ObservableProperty] public partial bool MoreFolders { get; private set; }

        public bool Browsing => HasServer && !Connected;
        public AvaloniaList<RemoteFolder> Folders { get; } = [];

        partial void OnConnectedChanged(bool value) => OnPropertyChanged(nameof(Browsing));

        partial void OnRootChanged(string value)
        {
            SelectedFolder = null;
            if (_directory != value)
                IsRepository = false;
        }

        public void OpenAnother()
        {
            if (_session != null)
                _launcher.OpenSSHOn(_session, ParentPath(Root));
        }

        internal LauncherPage OwnerPage => _launcher.Pages.FirstOrDefault(p => p.Data == this);

        internal void OpenRelated(string path)
        {
            if (!Connected || _session == null)
                return;
            foreach (var page in _launcher.Pages)
            {
                if (page.Data is RemoteRepository { Connected: true } other && other._session == _session && other.Root == path)
                {
                    _launcher.ActivePage = page;
                    return;
                }
            }
            _launcher.OpenSSHOn(_session, path, true);
        }

        public void UseServer(RemoteServer server) => UseServer(server, null);

        internal void UseServer(RemoteServer server, string folder, bool open = false)
        {
            if (_closed || Busy || ConnectingOrConnected || !Servers.Contains(server))
                return;
            _lifetime = new CancellationTokenSource();
            ConnectingOrConnected = true;
            Password = null;
            Host = server.Host;
            Port = server.Port;
            AttachServer(server);
            if (open)
            {
                Root = folder;
                OpenRepository();
            }
            else
            {
                _ = RunAsync(() => ListFoldersAsync(folder));
            }
        }

        private void AttachServer(RemoteServer server)
        {
            _session = server;
            server.Attach();
            server.Changed += OnRepositoryChanged;
            server.Disconnected += OnServerDisconnected;
            _diagnostics = server.Diagnostics;
            _node.Name = $"SSH · {server.Label}";
            Location = server.Label;
            AllowWrites = AllowNetwork = false;
            HasServer = true;
        }

        private void OnRepositoryChanged(string repoId)
        {
            if (repoId == _repoId)
                Invalidate();
        }

        private void OnServerDisconnected(string message)
        {
            Stop();
            Error = message + UnknownOperation();
        }

        private static string ParentPath(string path)
        {
            var index = path?.TrimEnd('/').LastIndexOf('/') ?? -1;
            return index < 0 ? null : index == 0 ? "/" : path[..index];
        }

        private string SelectedPath => SelectedFolder == null ? Root : $"{_directory.TrimEnd('/')}/{SelectedFolder.Name}";

        public void Browse() => BrowsePath(Root);
        public void Home() => BrowsePath(null);
        public void Up() => BrowsePath(Parent);
        public void EnterFolder() => BrowsePath(SelectedPath);

        public void LoadMoreFolders()
        {
            if (Browsing && MoreFolders)
                _ = RunAsync(() => ListFoldersAsync(_directory, true));
        }

        private void BrowsePath(string path)
        {
            if (Browsing)
                _ = RunAsync(() => ListFoldersAsync(path));
        }

        private async Task ListFoldersAsync(string path, bool append = false)
        {
            var result = await CallAsync("server.list", new Query { Path = path, Offset = append ? Folders.Count : 0 });
            if (!append)
            {
                SelectedFolder = null;
                Folders.Clear();
            }
            Root = _directory = result.Root;
            Parent = result.Parent;
            IsRepository = result.IsRepository;
            Folders.AddRange(result.Folders);
            MoreFolders = result.More;
        }

        [ObservableProperty] public partial string CloneSource { get; set; }
        [ObservableProperty] public partial string CloneFolder { get; set; }
        [ObservableProperty] public partial bool CloneRecursively { get; set; }
        [ObservableProperty] public partial bool CreateBare { get; set; }

        public void InitRepository() => CreateOnServer(false);

        public void CloneRepository() => CreateOnServer(true);

        private async void CreateOnServer(bool clone)
        {
            if (!Browsing || Busy || !AllowWrites || clone && !AllowNetwork)
                return;
            var session = _session;
            string created = null;
            await RunAsync(async () =>
            {
                var plan = await CallAsync("server.plan", new()
                {
                    Action = clone ? "clone" : "init",
                    Path = SelectedPath,
                    Url = clone ? CloneSource : null,
                    Target = clone ? CloneFolder : null,
                    Bare = CreateBare,
                    Recursive = !CreateBare && clone && CloneRecursively,
                    Write = AllowWrites,
                    Network = AllowNetwork,
                });
                if (!await App.AskConfirmAsync(session.Label + "\n\n" + plan.Text) || session != _session)
                    return;
                Writing = true;
                try
                {
                    created = (await CallAsync("server.create", new() { Ticket = plan.Ticket })).Root;
                }
                finally
                {
                    Writing = false;
                }
            });
            if (created != null && session == _session)
            {
                SelectedFolder = null;
                Root = created;
                CloneSource = CloneFolder = null;
                CreateBare = CloneRecursively = false;
                OpenRepository();
            }
        }

        public void OpenRepository()
        {
            if (!Browsing || Busy)
                return;
            var path = SelectedPath;
            if (path?.StartsWith('/') != true && path != "~" && path?.StartsWith("~/", StringComparison.Ordinal) != true)
            {
                Error = App.Text("RemoteSSH.InvalidPath");
                return;
            }

            _ = RunAsync(async () =>
            {
                var request = new Query
                {
                    Path = path,
                    Write = AllowWrites,
                    Network = AllowWrites && AllowNetwork,
                };
                Reply repo;
                try
                {
                    repo = await CallAsync("repo.open", request);
                }
                catch (RepositoryException e) when (Models.SafeDirectories.IsUntrustedRepository(e.Message))
                {
                    var session = _session;
                    if (session == null || !await App.AskConfirmAsync(App.Text("RemoteSSH.TrustPrompt", session.Label, path)) || session != _session)
                        return;
                    repo = await CallAsync("repo.open", request with { TrustDirectory = true });
                }
                _repoId = repo.RepoId;
                try
                {
                    await ShowRepositoryAsync(repo);
                }
                catch
                {
                    if (!Connected && _repoId == repo.RepoId)
                    {
                        _repoId = null;
                        await _session.CloseRepositoryAsync(repo.RepoId);
                    }
                    throw;
                }
            });
        }

        private async Task ShowRepositoryAsync(Reply repo)
        {
            Root = repo.Root;
            var current = (_session.Host, _session.Port, Root);
            if (_previous != current)
            {
                _draft = null;
                _previous = current;
            }

            if (_unresolved != null)
                await CheckResultAsync();
            CanWrite = repo.Capabilities.Contains("write") && _unresolved == null;
            Location = $"{_session.Label}   ·   {Root}";
            _node.Name = $"SSH · {_session.Label} / {Root[(Root.LastIndexOf('/') + 1)..]}";
            Workspace = new Repository(this, repo.Bare);
            Workspace.WorkingCopy.CommitMessage = _draft ?? string.Empty;
            Update(repo);
            Connected = true;
            Folders.Clear();
            _timer.Start();
            await Workspace.LoadOptionsAsync();
            if (Connected)
                await LoadHistoryAsync(false);
        }

        private string _directory;
    }
}
