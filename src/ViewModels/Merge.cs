using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace SourceGit.ViewModels
{
    public enum MergeTestingState
    {
        Disabled = 0,
        Testing,
        WillCauseConflicts,
        UnknownError,
        NoConflicts,
    }

    public class Merge : Popup
    {
        public object Source
        {
            get;
        }

        public string Into
        {
            get;
        }

        public Models.MergeMode Mode
        {
            get => _mode;
            set
            {
                if (SetProperty(ref _mode, value))
                {
                    CanEditMessage = _mode == Models.MergeMode.Default || _mode == Models.MergeMode.NoFastForward;
                    OnPropertyChanged(nameof(ShowMessageEditor));
                }
            }
        }

        public bool CanEditMessage
        {
            get => _canEditMessage;
            set => SetProperty(ref _canEditMessage, value);
        }

        public bool Edit
        {
            get => _edit;
            set
            {
                if (SetProperty(ref _edit, value))
                    OnPropertyChanged(nameof(ShowMessageEditor));
            }
        }

        public bool ShowMessageEditor => !_repo.IsLocal && Edit && CanEditMessage;
        public string Message { get; set; }

        private string SourceHead => Source switch
        {
            Models.Branch branch => branch.Head,
            Models.Tag tag => tag.SHA,
            _ => ((Models.Commit)Source).SHA,
        };

        public MergeTestingState TestingState
        {
            get => _testingState;
            private set => SetProperty(ref _testingState, value);
        }

        public Merge(Repository repo, Models.Branch source, string into, bool forceFastForward)
        {
            _repo = repo;
            _head = repo.CurrentBranch?.Head;
            _sourceName = source.FriendlyName;

            Source = source;
            Into = into;
            Mode = forceFastForward ? Models.MergeMode.FastForward : AutoSelectMergeMode();

            if (!forceFastForward)
                Test();
        }

        public Merge(Repository repo, Models.Commit source, string into)
        {
            _repo = repo;
            _head = repo.CurrentBranch?.Head;
            _sourceName = source.SHA;

            Source = source;
            Into = into;
            Mode = AutoSelectMergeMode();

            Test();
        }

        public Merge(Repository repo, Models.Tag source, string into)
        {
            _repo = repo;
            _head = repo.CurrentBranch?.Head;
            _sourceName = source.Name;

            Source = source;
            Into = into;
            Mode = AutoSelectMergeMode();

            Test();
        }

        public override async Task<bool> Sure()
        {
            if (_repo.Remote is { } remote)
            {
                var applied = await remote.WriteAsync(new()
                {
                    Action = "ref-merge",
                    Left = _head,
                    Right = SourceHead,
                    SourceRef = Source switch
                    {
                        Models.Branch branch => branch.FullName,
                        Models.Tag tag => "refs/tags/" + tag.Name,
                        _ => null,
                    },
                    Ref = new() { Mode = Mode.Arg },
                    Message = ShowMessageEditor ? Message : null,
                });
                if (applied && (Mode == Models.MergeMode.Squash || Mode == Models.MergeMode.DontCommit))
                {
                    await remote.ReadAsync(async () =>
                    {
                        var result = await remote.CallAsync("ref.merge-message", new()
                        {
                            Target = Mode == Models.MergeMode.Squash ? "squash" : "merge",
                        });
                        if (!string.IsNullOrEmpty(result.Text))
                            _repo.SetCommitMessage(result.Text);
                    });
                }
                return applied;
            }

            using var lockWatcher = _repo.LockWatcher();
            _repo.ClearCommitMessage();
            ProgressDescription = $"Merging '{_sourceName}' into '{Into}' ...";

            var log = _repo.CreateLog($"Merging '{_sourceName}' into '{Into}'");
            Use(log);

            var succ = await new Commands.Merge(_repo.FullPath, _sourceName, Mode.Arg, _canEditMessage && Edit)
                .Use(log)
                .ExecAsync();

            if (succ)
            {
                var squashMsgFile = Path.Combine(_repo.GitDir, "SQUASH_MSG");
                if (Mode == Models.MergeMode.Squash && File.Exists(squashMsgFile))
                {
                    var msg = await File.ReadAllTextAsync(squashMsgFile);
                    _repo.SetCommitMessage(msg);
                }

                await _repo.AutoUpdateSubmodulesAsync(log);
            }

            log.Complete();

            if (succ && _repo.SelectedViewIndex == 0)
            {
                var head = await new Commands.QueryRevisionByRefName(_repo.FullPath, "HEAD").GetResultAsync();
                _repo.NavigateToCommit(head, true);
            }

            return true;
        }

        private Models.MergeMode AutoSelectMergeMode()
        {
            var config = _repo.IsLocal ? new Commands.Config(_repo.FullPath).Get($"branch.{Into}.mergeoptions") : null;
            return SelectMergeMode(config);
        }

        private Models.MergeMode SelectMergeMode(string config)
        {
            var mode = config switch
            {
                "--ff-only" => Models.MergeMode.FastForward,
                "--no-ff" => Models.MergeMode.NoFastForward,
                "--squash" => Models.MergeMode.Squash,
                "--no-commit" or "--no-ff --no-commit" => Models.MergeMode.DontCommit,
                _ => null,
            };

            if (mode != null)
                return mode;

            var preferredMergeModeIdx = _repo.Settings.PreferredMergeMode;
            if (preferredMergeModeIdx < 0 || preferredMergeModeIdx >= Models.MergeMode.Supported.Length)
                return Models.MergeMode.Default;

            return Models.MergeMode.Supported[preferredMergeModeIdx];
        }

        private void Test()
        {
            if (_repo.Remote is { } remote)
            {
                var original = Mode;
                var current = _repo.CurrentBranch;
                if (current is not { IsDetachedHead: false })
                    return;
                TestingState = MergeTestingState.Testing;
                _ = remote.ReadAsync(async () =>
                {
                    var config = await remote.CallAsync("ref.merge-mode", new() { SourceRef = current.FullName, Right = _head });
                    if (Mode == original && !Edit)
                        Mode = SelectMergeMode(config.Text);

                    var result = await remote.CallAsync("ref.test-merge", new() { Left = _head, Right = SourceHead });
                    TestingState = result.State switch
                    {
                        "clean" => MergeTestingState.NoConflicts,
                        "conflict" => MergeTestingState.WillCauseConflicts,
                        "unsupported" => MergeTestingState.Disabled,
                        _ => MergeTestingState.UnknownError,
                    };
                });
                return;
            }

            if (Native.OS.GitVersion < Models.GitVersions.TESTING_MERGE)
                return;

            TestingState = MergeTestingState.Testing;

            Task.Run(async () =>
            {
                var exitCode = await new Commands.MergeTree(_repo.FullPath, _sourceName, Into)
                    .GetExitCodeAsync()
                    .ConfigureAwait(false);

                Dispatcher.UIThread.Post(() => TestingState = exitCode switch
                {
                    0 => MergeTestingState.NoConflicts,
                    1 => MergeTestingState.WillCauseConflicts,
                    _ => MergeTestingState.UnknownError,
                });
            });
        }

        private readonly Repository _repo = null;
        private readonly string _sourceName;
        private readonly string _head;
        private bool _edit;
        private Models.MergeMode _mode = Models.MergeMode.Default;
        private bool _canEditMessage = true;
        private MergeTestingState _testingState = MergeTestingState.Disabled;
    }
}
