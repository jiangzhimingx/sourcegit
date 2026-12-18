using System;
using System.Threading.Tasks;

using Avalonia.Threading;
using SourceGit.Contracts;
using SourceGit.RemoteClient;

namespace SourceGit.ViewModels
{
    // A transport is shared only by tabs in the same launcher. Each tab owns
    // its repo ID, access flags, pending operations and watcher subscription.
    public sealed class RemoteServer
    {
        public string Host { get; }
        public string Port { get; }
        public string Label => string.IsNullOrEmpty(Port) ? Host : $"{Host}:{Port}";

        internal SshDiagnostics Diagnostics { get; }
        internal event Action<string> Changed;
        internal event Action<string> Disconnected;

        internal RemoteServer(string host, string port, RemoteSession session, SshDiagnostics diagnostics)
        {
            Host = host;
            Port = port;
            Diagnostics = diagnostics;
            _session = session;
            session.RepositoryChanged += id => Dispatcher.UIThread.Post(() => Changed?.Invoke(id));
            session.Disconnected += message => Dispatcher.UIThread.Post(() => Disconnected?.Invoke(message));
        }

        internal void Attach() => _users++;

        internal bool Release(string repoId)
        {
            if (--_users == 0)
            {
                _ = _session.DisposeAsync();
                return true;
            }
            if (repoId != null)
                _ = CloseRepositoryAsync(repoId);
            return false;
        }

        // Once a request is on the shared stream it must finish even if its
        // original tab closes. The caller drops late replies for detached tabs.
        internal Task<Reply> CallAsync(string method, Query query) => _session.CallAsync(method, query);

        internal async Task CloseRepositoryAsync(string id)
        {
            try
            {
                await _session.CallAsync("repo.close", new Query { RepoId = id });
            }
            catch (Exception e)
            {
                // The last tab may already have closed the SSH process.
                Diagnostics.Failure(e);
            }
        }

        private readonly RemoteSession _session;
        private int _users;
    }
}
