using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Avalonia.Collections;
using CommunityToolkit.Mvvm.ComponentModel;

using SourceGit.Contracts;
using SourceGit.Models;
using SourceGit.RemoteClient;

namespace SourceGit.ViewModels
{
    public partial class RemoteRepository
    {
        private const string CredentialService = "SourceGit Remote SSH";

        [ObservableProperty] public partial string Port { get; set; }
        [ObservableProperty] public partial string Password { get; set; }
        [ObservableProperty] public partial bool RememberConnection { get; set; }
        [ObservableProperty] public partial bool RememberPassword { get; set; }
        [ObservableProperty] public partial SshConnection SelectedConnection { get; set; }
        [ObservableProperty] public partial string ServerFile { get; set; }
        [ObservableProperty] public partial SshServerInfo DetectedServer { get; private set; }

        public AvaloniaList<SshConnection> SavedConnections => Preferences.Instance.SSHConnections;
        public bool CanSavePassword => Native.OS.Keychain != null;
        public bool HasSavedPassword => SelectedConnection?.CredentialId != null;
        public string PasswordHint => App.Text(HasSavedPassword && RememberPassword ? "RemoteSSH.SavedPassword" : "RemoteSSH.PasswordHint");
        private string HostLabel => string.IsNullOrWhiteSpace(Port) ? Host : $"{Host}:{Port}";

        private (SshTarget Target, string Value)? _pendingPassword;
        private bool _updatingSelection;

        partial void OnRememberConnectionChanged(bool value)
        {
            if (!value)
                RememberPassword = false;
        }

        partial void OnRememberPasswordChanged(bool value)
        {
            if (value)
                RememberConnection = true;
            OnPropertyChanged(nameof(PasswordHint));
        }

        partial void OnSelectedConnectionChanged(SshConnection value)
        {
            OnPropertyChanged(nameof(HasSavedPassword));
            OnPropertyChanged(nameof(PasswordHint));
            if (!_updatingSelection && value != null)
                FillConnection(value);
        }

        partial void OnHostChanged(string value) => ResetTarget();
        partial void OnPortChanged(string value) => ResetTarget();

        private void ResetTarget()
        {
            if (_updatingSelection)
                return;

            Password = ServerFile = null;
            DetectedServer = null;
            SelectedConnection = null;
            RememberPassword = AllowWrites = AllowNetwork = Install = false;
        }

        public void NewConnection() => FillConnection(null);

        private void FillConnection(SshConnection connection)
        {
            _updatingSelection = true;
            SelectedConnection = connection;
            Host = connection?.Host;
            Port = connection?.Port;
            Root = connection?.Root;
            Password = Error = ServerFile = null;
            DetectedServer = null;
            RememberConnection = connection != null;
            RememberPassword = CanSavePassword && HasSavedPassword;
            AllowWrites = AllowNetwork = Install = false;
            _updatingSelection = false;
        }

        public void ForgetConnection() => Forget(true);
        public void ForgetPassword() => Forget(false);

        private void Forget(bool remove)
        {
            if (SelectedConnection is not { } profile || Busy || Connected)
                return;

            _ = RunAsync(async () =>
            {
                if (profile.CredentialId != null)
                {
                    if (!CanSavePassword)
                        throw new RepositoryException(App.Text("RemoteSSH.NoKeychain"));
                    await Task.Run(() => Native.OS.Keychain.Erase(CredentialService, profile.CredentialId));
                }

                SavedConnections.Remove(profile);
                var replacement = remove ? null : profile with { CredentialId = null };
                if (replacement != null)
                    SavedConnections.Insert(0, replacement);
                FillConnection(replacement);
                Preferences.Instance.Save();
            });
        }

        private async Task<RemoteSession> OpenSSHAsync(bool detectOnly, CancellationToken ct)
        {
            var options = new SshOptions(Host.Trim(), Install)
            {
                Port = string.IsNullOrWhiteSpace(Port) ? null : int.Parse(Port),
                ServerFile = ServerFile,
            };
            var secret = Password;
            var saved = RememberPassword ? SelectedConnection : null;
            SshTarget target = null;
            if (!string.IsNullOrEmpty(secret) || saved?.CredentialId != null)
            {
                target = await options.ResolveTargetAsync(ct);
                if (string.IsNullOrEmpty(secret))
                {
                    if (saved.KeyFor(target) != saved.CredentialId)
                        throw new RepositoryException(App.Text("RemoteSSH.TargetChanged"));
                    try
                    {
                        secret = await Task.Run(() => Native.OS.Keychain.Read(CredentialService, saved.CredentialId), ct);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        throw new RepositoryException(App.Text("RemoteSSH.KeychainReadFailed"));
                    }
                }
            }

            using var auth = target == null ? null : new SshPassword(target, secret);
            options = options with { Password = auth };
            if (detectOnly)
            {
                DetectedServer = null;
                DetectedServer = await options.DetectAsync(ct);
                return null;
            }

            try
            {
                var remote = await RemoteSession.ConnectAsync(options, ct);
                if (RememberPassword && target != null && (!string.IsNullOrEmpty(Password) || saved?.Root != Root))
                    _pendingPassword = (target, secret);
                Password = null;
                return remote;
            }
            catch (ServerRequiredException e)
            {
                DetectedServer = e.Server;
                Error = App.Text("RemoteSSH.ServerRequired", e.Server.FileName);
                return null;
            }
            catch
            {
                Password = null;
                throw;
            }
        }

        private async Task SaveConnectionAsync(CancellationToken ct)
        {
            if (!RememberConnection)
                return;

            var profile = new SshConnection(Host.Trim(), Port?.Trim() ?? "", Root, null);
            var previous = SavedConnections.FirstOrDefault(x => x.Host == profile.Host && x.Port == profile.Port && x.Root == profile.Root);
            // Key-based login or reopening an existing profile must not rewrite or remove a stored password.
            if (previous != null && _pendingPassword == null)
                return;
            try
            {
                if (_pendingPassword is { } password && CanSavePassword)
                {
                    var id = profile.KeyFor(password.Target);
                    try
                    {
                        await Task.Run(() => Native.OS.Keychain.Store(CredentialService, id, password.Value), ct);
                        profile = profile with { CredentialId = id };
                        if (previous?.CredentialId != null && previous.CredentialId != id)
                            await Task.Run(() => Native.OS.Keychain.Erase(CredentialService, previous.CredentialId), ct);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        Error = App.Text("RemoteSSH.SaveFailed");
                        if (previous != null && profile.CredentialId == null)
                            return;
                    }
                }
                _updatingSelection = true;
                if (previous != null)
                    SavedConnections.Remove(previous);
                SavedConnections.Insert(0, profile);
                SelectedConnection = profile;
                Preferences.Instance.Save();
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Error = App.Text("RemoteSSH.SaveFailed");
            }
            finally
            {
                _updatingSelection = false;
                _pendingPassword = null;
            }
        }
    }
}
