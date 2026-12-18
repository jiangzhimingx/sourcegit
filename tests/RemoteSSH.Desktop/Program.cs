using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Fonts;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SourceGit;
using SourceGit.ViewModels;
using Views = SourceGit.Views;
using Models = SourceGit.Models;

if (SourceGit.RemoteClient.SshPassword.TryRespond(args, out var exitCode))
    return exitCode;

SourceGit.Native.OS.SetupBasicDirectories();
AppBuilder.Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .WithInterFont()
    .ConfigureFonts(manager => manager.AddFontCollection(new EmbeddedFontCollection(
        new Uri("fonts:SourceGit"), new Uri("avares://SourceGit/Resources/Fonts"))))
    .SetupWithoutStarting();

Preferences.Instance.SetCanModify();
var sshLauncher = new Launcher(null);
sshLauncher.OpenSSH();
var vm = (RemoteRepository)sshLauncher.ActivePage.Data;
vm.Host = args[0];
vm.Install = true;
vm.RememberConnection = true;
var window = new Window
{
    Width = 1100,
    Height = 700,
    Content = new Views.LauncherPage { DataContext = sshLauncher.ActivePage },
};
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
int code = 1;

void Capture(string name)
{
    if (args.Length < 3)
        return;
    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    using var frame = window.CaptureRenderedFrame();
    frame.Save(Path.Combine(args[2], name + ".png"));
}

async Task ConnectHostAsync()
{
    vm.Connect();
    await UntilAsync(() => !vm.Busy && vm.HasServer);
    if (vm.Connected || vm.Workspace != null || !vm.Browsing)
        throw new Exception("SSH login must not implicitly open a repository.");
}

async Task UntilAsync(Func<bool> condition)
{
    for (int i = 0; i < 400; i++)
    {
        await Task.Delay(50);
        if (!string.IsNullOrEmpty(vm.Error))
            throw new Exception(vm.Error);
        if (condition())
            return;
    }
    throw new TimeoutException($"Connected {vm.Connected}, selected {vm.Workspace?.Histories.SelectedCommits.Count}, detail {vm.Workspace?.Histories.DetailContext}");
}

Dispatcher.UIThread.Post(async () =>
{
    try
    {
        window.Show();
        await Task.Delay(100);
        if (args.Length == 5 && args[3] == "save-password")
        {
            if (!vm.CanSavePassword || vm.SavedConnections.Count > 0)
                throw new Exception("Expected an isolated keychain and an empty profile list.");
            vm.Port = "2222";
            var password = Console.ReadLine();
            vm.Password = password;
            vm.RememberPassword = true;
            vm.Detect();
            await UntilAsync(() => !vm.Busy && vm.DetectedServer != null);
            if (vm.SavedConnections.Count != 0 || vm.DetectedServer.Installed)
                throw new Exception("Detection persisted credentials or picked the wrong server.");
            vm.ServerFile = args[4];
            vm.Install = true;
            await ConnectHostAsync();
            vm.Root = args[1];
            vm.OpenRepository();
            await UntilAsync(() => !vm.Busy && vm.Connected);
            if (vm.DiagnosticsText.Contains(password) || vm.DiagnosticsText.Contains(args[1]) || vm.DiagnosticsText.Contains(args[0]))
                throw new Exception("Sensitive information in diagnostics.");
            if (vm.SavedConnections.Single().CredentialId == null || !string.IsNullOrEmpty(vm.Password))
                throw new Exception("Keychain reference or password clearing failed.");
            if (File.ReadAllText(Path.Combine(SourceGit.Native.OS.BasicDirectories.ConfigDir, "preference.json")).Contains(password))
                throw new Exception("Password persisted in preferences.");
            vm.Disconnect();
            Console.WriteLine("Password SSH, manual installation and keychain save passed.");
            code = 0;
            return;
        }
        if (args.Length == 4 && args[3] == "reuse-password")
        {
            var profile = vm.SavedConnections.Single();
            vm.SelectedConnection = profile;
            if (!vm.HasSavedPassword || vm.Port != "2222" || vm.Root != null || vm.AllowWrites || vm.AllowNetwork || vm.Install)
                throw new Exception("Incorrect saved profile or elevated permissions.");
            vm.Password = "unsent";
            vm.Port = "2223";
            if (vm.SelectedConnection != null || !string.IsNullOrEmpty(vm.Password) || vm.RememberPassword)
                throw new Exception("Credentials followed a changed port.");
            vm.SelectedConnection = profile;
            vm.Detect();
            await UntilAsync(() => !vm.Busy && vm.DetectedServer?.Installed == true);
            await Task.Delay(180);
            Capture("saved");
            await ConnectHostAsync();
            vm.Root = args[1];
            vm.OpenRepository();
            await UntilAsync(() => !vm.Busy && vm.Connected);
            vm.Disconnect();
            vm.ForgetPassword();
            await UntilAsync(() => !vm.Busy && !vm.HasSavedPassword);
            vm.ForgetConnection();
            await UntilAsync(() => !vm.Busy && vm.SavedConnections.Count == 0);
            Console.WriteLine("Restart, password reuse, endpoint isolation and forget passed.");
            code = 0;
            return;
        }
        Capture("connect");
        vm.Detect();
        await UntilAsync(() => !vm.Busy && vm.DetectedServer != null);
        await Task.Delay(120);
        Capture("detected");
        await ConnectHostAsync();
        await UntilAsync(() => vm.Folders.Any(f => f.IsRepository && f.Name == Path.GetFileName(args[1])));
        Capture("folders");
        var pathBox = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "RemotePath");
        pathBox.Focus();
        pathBox.Text = Path.Combine(Path.GetDirectoryName(args[1]), "remote rep");
        pathBox.CaretIndex = pathBox.Text.Length;
        await Task.Delay(400);
        Capture("complete");
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        await UntilAsync(() => vm.Root == args[1] + "/");
        if (vm.Connected || vm.Folders.Count == 0)
            throw new Exception("Tab should complete without opening a repository.");
        vm.SelectedFolder = vm.Folders.Single(f => f.Name == Path.GetFileName(args[1]));
        vm.EnterFolder();
        await UntilAsync(() => !vm.Busy && vm.Root == args[1] && vm.Folders.Any(f => f.Name == "nested"));
        var traceFile = Path.Combine(Path.GetDirectoryName(args[1]), "desktop-git-trace");
        var previousTrace = Environment.GetEnvironmentVariable("GIT_TRACE2_EVENT");
        Environment.SetEnvironmentVariable("GIT_TRACE2_EVENT", traceFile);
        vm.AllowWrites = true;
        vm.OpenRepository();
        await UntilAsync(() => vm.Connected && !vm.Busy && vm.Workspace?.Histories.Commits.Count > 0);
        var repo = vm.Workspace;
        var history = repo.Histories;
        var working = repo.WorkingCopy;
        DiffContext Patch() => working.DetailContext as DiffContext;
        bool HasChange(DiffContext diff, string added, string removed) =>
            diff?.Content is TextDiffContext text &&
            text.Data.Lines.Any(l => l.Type == Models.TextDiffLineType.Added && l.Content == added) &&
            text.Data.Lines.Any(l => l.Type == Models.TextDiffLineType.Deleted && l.Content == removed);
        bool Visible<T>() where T : Control => window.GetVisualDescendants().OfType<T>().Any(x => x.IsEffectivelyVisible);
        if (repo.IsLocal || repo.CurrentBranch?.Name != "main" || repo.LocalBranchesCount != 2 ||
            repo.Tags.Single().SHA != history.Commits[^1].SHA || !repo.Tags[0].IsAnnotated || repo.Tags[0].Message != "first" || repo.StashesCount != 1)
            throw new Exception("Missing remote branches, tags or stashes.");

        if (repo.Submodules.Single() is not { Path: "deps/module 中文", Status: Models.SubmoduleStatus.RevisionChanged } ||
            repo.Worktrees.Count != 2 || !repo.Worktrees[0].IsCurrent || !repo.Worktrees[1].IsLocked ||
            repo.Branches.Single(b => b.Name == "feature").WorktreePath != repo.Worktrees[1].FullPath)
            throw new Exception($"Incorrect remote layout. Module={repo.Submodules.Single().Status}, worktrees={repo.Worktrees.Count}, locked={repo.Worktrees.LastOrDefault()?.IsLocked}.");
        repo.IsSubmoduleGroupExpanded = repo.IsWorktreeGroupExpanded = true;
        repo.ShowSubmodulesAsTree = false;
        await Task.Delay(200);
        Capture("layout");
        var parent = sshLauncher.ActivePage;
        repo.OpenSubmodule(repo.Submodules[0].Path);
        var child = (RemoteRepository)sshLauncher.ActivePage.Data;
        await UntilAsync(() => !child.Busy && child.Connected);
        if (child.Root != Path.Combine(args[1], repo.Submodules[0].Path) || child.Servers.Count != 1 || child.CanWrite)
            throw new Exception("Submodule didn't open on the same SSH server with independent permissions.");
        sshLauncher.CloseTab(sshLauncher.ActivePage);
        sshLauncher.ActivePage = parent;
        await repo.CheckoutBranchAsync(repo.Branches.Single(b => b.Name == "feature"));
        var linked = (RemoteRepository)sshLauncher.ActivePage.Data;
        await UntilAsync(() => !linked.Busy && linked.Connected);
        if (!linked.Workspace.Worktrees[1].IsCurrent || linked.Workspace.CurrentBranch.Name != "feature")
            throw new Exception("Expected the branch's existing linked checkout.");
        linked.Workspace.OpenWorktree(linked.Workspace.Worktrees[0]);
        if (sshLauncher.ActivePage != parent || sshLauncher.Pages.Count != 2)
            throw new Exception("Expected the existing main tab to be selected.");
        sshLauncher.CloseTab(sshLauncher.Pages.Single(p => p.Data == linked));
        repo.CreateNewBranch();
        if (parent.Popup is not CreateBranch)
            throw new Exception("SSH branch action did not open the native dialog.");
        parent.Popup = null;
        repo.CreateNewTag();
        if (parent.Popup is not CreateTag)
            throw new Exception("SSH tag action did not open the native dialog.");
        parent.Popup = null;
        await repo.StashAllAsync(false);
        if (parent.Popup is not StashChanges)
            throw new Exception("SSH stash action did not open the native dialog.");
        parent.Popup = null;
        repo.AddRemote();
        if (parent.Popup is not AddRemote)
            throw new Exception("SSH remote settings did not open the native dialog.");
        parent.Popup = null;
        var config = new RepositoryConfigure(repo);
        if (config.IsLocal || string.IsNullOrWhiteSpace(config.UserName))
            throw new Exception("Remote repository settings not loaded.");
        var palette = new OpenFileCommandPalette(repo);
        await UntilAsync(() => !palette.IsLoading && palette.VisibleFiles?.Contains("file") == true);
        var interactive = new InteractiveRebase(repo, history.Commits[^1]);
        await UntilAsync(() => !interactive.IsLoading && interactive.Items.Count == 2);
        repo.AddWorktree();
        if (parent.Popup is not AddWorktree add || !add.WorktreePath.StartsWith(args[1] + "-worktrees/"))
            throw new Exception("Remote worktree popup used a desktop path.");
        parent.Popup = null;
        repo.SelectedViewIndex = 1;
        await UntilAsync(() => Visible<Views.WorkingCopy>() && Visible<Views.RepositoryToolbar>());
        working.UseAmend = true;
        await UntilAsync(() => working.Staged.Any(x => x.Path == "file") && working.CommitMessage.Contains("new"));
        working.SelectedStaged = new(new[] { working.Staged.Single(x => x.Path == "file") });
        await UntilAsync(() => HasChange(Patch(), "new", "middle"));
        Capture("amend");
        working.UseAmend = false;
        await UntilAsync(() => working.Staged.Count == 0);
        working.SelectedUnstaged = new(new[] { working.Unstaged.Single(x => x.Path == "deps/module 中文") });
        await UntilAsync(() => Patch()?.Content is Models.SubmoduleDiff { CanOpenDetails: true });
        var moduleDiff = (Models.SubmoduleDiff)Patch().Content;
        if (moduleDiff.New.Commit.Subject != "module v2" || moduleDiff.Old.Commit.Subject != "module v1")
            throw new Exception("Remote gitlink lookup did not resolve both revisions.");
        var moduleCompare = new SubmoduleRevisionCompare(moduleDiff);
        await UntilAsync(() => HasChange(moduleCompare.DiffContext, "v2", "v1"));
        Capture("module-diff");
        var moduleHistory = new FileHistories(repo, "deps/module 中文");
        await UntilAsync(() => !moduleHistory.IsLoading);
        moduleHistory.SelectedRevisions = [moduleHistory.Revisions.Single()];
        var initialModule = (FileHistoriesSingleRevision)moduleHistory.ViewContent;
        initialModule.IsDiffMode = false;
        await UntilAsync(() => initialModule.ViewContent is FileHistoriesRevisionFile
        {
            Content: Models.RevisionSubmodule { Commit.Subject: "module v1" }
        });
        var fileHistory = new FileHistories(repo, "file");
        await UntilAsync(() => !fileHistory.IsLoading);
        fileHistory.SelectedRevisions = [fileHistory.Revisions[^1], fileHistory.Revisions[0]];
        var range = (FileHistoriesCompareRevisions)fileHistory.ViewContent;
        await UntilAsync(() => HasChange(range.ViewContent, "new", "old"));
        range.Swap();
        await UntilAsync(() => HasChange(range.ViewContent, "old", "new"));
        working.SelectedUnstaged = new(new[] { working.Unstaged.Single(x => x.Path == "file") });
        await UntilAsync(() => Patch()?.CanStageRemote == true && Visible<Views.DiffView>());
        Capture("working");
        var reviewed = Patch();
        var text = (TextDiffContext)reviewed.Content;
        var (start, end) = text.FindRangeByIndex(text.Data.Lines, 1);
        var chunk = new TextDiffSelectedChunk(0, 80, start, end, true, false);
        if (!text.Option.CanStageHunks || !text.Option.CanDiscard || start < 0 || end <= start)
            throw new Exception("Missing selection or discard controls in the writable remote diff.");
        text.SelectedChunk = chunk;
        await Task.Delay(100);
        if (!window.GetVisualDescendants().OfType<Button>().Any(x => x.Name == "BtnStageChunk" && x.IsEffectivelyVisible))
            throw new Exception("Missing working copy hunk button.");
        await File.AppendAllTextAsync(Path.Combine(vm.Root, "file"), "different\n");
        vm.Refresh();
        await UntilAsync(() => !vm.Busy && Patch()?.CanStageRemote == true &&
            Patch().Content is TextDiffContext updated && updated.Data.Lines.Any(x => x.Content == "different"));
        if (reviewed.CanStageRemote)
            throw new Exception("External edit left the stale hunk enabled.");
        repo.SelectedViewIndex = 0;
        await UntilAsync(() => Visible<Views.HistoriesCommitList>() && Visible<Views.CommitGraph>());
        var list = window.GetVisualDescendants().OfType<Views.HistoriesCommitList>().Single();
        list.SelectedItem = history.Commits[0];
        await UntilAsync(() => history.DetailContext is CommitDetail { Changes.Count: > 0 });
        var detail = (CommitDetail)history.DetailContext;
        Capture("history");
        detail.ActiveTabIndex = 1;
        await UntilAsync(() => HasChange(detail.DiffContext, "new", "middle"));
        detail.ActiveTabIndex = 2;
        var tree = await detail.GetRevisionFilesUnderFolderAsync("");
        await detail.ViewRevisionFileAsync(tree.Single(f => f.Path == "file"));
        if (detail.ViewRevisionFileContent is not Models.RevisionTextFile { Content: "new\n" })
            throw new Exception("Remote revision file was not read from the commit.");
        detail.ActiveTabIndex = 1;
        var last = list.GetVisualDescendants().OfType<DataGridRow>().Single(row => row.DataContext == history.Commits[^1]);
        var point = last.TranslatePoint(new Point(110, 10), window).Value;
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
        await UntilAsync(() => history.DetailContext is RevisionCompare cmp && HasChange(cmp.DiffContext, "new", "old"));
        Capture("compare");
        Preferences.Instance.UseSideBySideDiff = true;
        ((RevisionCompare)history.DetailContext).DiffContext.CheckSettings();
        await UntilAsync(() => ((RevisionCompare)history.DetailContext).DiffContext.Content is TwoSideTextDiff);
        Capture("split");
        Preferences.Instance.UseSideBySideDiff = false;
        var comparison = (RevisionCompare)history.DetailContext;
        comparison.Swap();
        await UntilAsync(() => HasChange(comparison.DiffContext, "old", "new"));
        history.IsSearchingCommits = true;
        history.SearchCommitContext.Filter = "middle";
        history.SearchCommitContext.StartSearch();
        await UntilAsync(() => history.SearchCommitContext.Results is { Count: 1 });
        history.IsSearchingCommits = false;
        history.Compare(history.Commits[^1], history.Commits[0]);
        await UntilAsync(() => history.DetailContext is RevisionCompare cmp && HasChange(cmp.DiffContext, "new", "old"));
        repo.SelectedViewIndex = 2;
        repo.StashesPage.SelectedStash = repo.StashesPage.Stashes.Single();
        await UntilAsync(() => Visible<Views.StashesPage>() && repo.StashesPage.DiffContext?.Content is TextDiffContext);
        Capture("stash");
        vm.OpenAnother();
        var next = (RemoteRepository)sshLauncher.ActivePage.Data;
        window.Content = new Views.LauncherPage { DataContext = sshLauncher.ActivePage };
        await UntilAsync(() => !next.Busy && next.Browsing);
        if (next.Servers.Count != 1 || next.AllowWrites || next.AllowNetwork)
            throw new Exception("New tab must share login, not repository permissions.");
        next.Root = Path.Combine(args[1], "does-not-exist");
        next.OpenRepository();
        await UntilAsync(() => !next.Busy && !string.IsNullOrEmpty(next.Error));
        if (!next.Browsing || !next.DiagnosticsText.Contains("repo.open failed") ||
            next.DiagnosticsText.Contains("does-not-exist") || next.DiagnosticsText.Contains(args[0]))
            throw new Exception("Missing safe diagnostics for failed open.");
        await Task.Delay(100);
        Capture("failed-open");
        var copy = window.GetVisualDescendants().OfType<Views.RemoteLogButton>().Last(x => x.IsEffectivelyVisible);
        var buttonPoint = copy.TranslatePoint(new Point(8, 8), window).Value;
        window.MouseDown(buttonPoint, MouseButton.Left);
        window.MouseUp(buttonPoint, MouseButton.Left);
        await Task.Delay(100);
        var copied = await window.Clipboard.TryGetTextAsync();
        if (copied == null || !copied.Contains("repo.open failed") || !copied.Contains("server.list ok") ||
            copied.Contains(args[0]) || copied.Contains(args[1]) || copied.Contains("does-not-exist"))
            throw new Exception("Failed to copy redacted diagnostics from the error bar.");
        next.Root = Path.Combine(args[1], "nested");
        next.OpenRepository();
        await UntilAsync(() => next.Connected && !next.Busy);
        if (!next.DiagnosticsText.Contains("repo=#") || !next.DiagnosticsText.Contains("write=False") || !next.DiagnosticsText.Contains("write=True"))
            throw new Exception("Missing anonymous repository and access information.");
        if (next.CanWrite || !vm.CanWrite || next.Workspace == vm.Workspace || next.Workspace.Histories.Commits.Count != 0)
            throw new Exception("Repository state or authorization crossed tabs.");
        vm.Disconnect();
        next.Refresh();
        await UntilAsync(() => !next.Busy);
        if (!next.Connected || !string.IsNullOrEmpty(next.Error) || next.Servers.Count != 1)
            throw new Exception("Disconnecting one tab killed the shared transport.");
        window.Content = new Views.LauncherPage { DataContext = sshLauncher.Pages[0] };
        await Task.Delay(100);
        Capture("active");
        vm.UseServer(vm.Servers.Single());
        await UntilAsync(() => !vm.Busy && vm.Browsing);
        next.Close();
        vm.Disconnect();
        if (vm.Servers.Count != 0)
            throw new Exception("Last tab did not release SSH transport.");
        if (vm.Connected)
            throw new Exception("Disconnect failed.");
        var saved = vm.SavedConnections.Single();
        if (saved.Root != null || saved.Label.Contains(args[1]))
            throw new Exception("A saved host should not include the repository path.");
        vm.NewConnection();
        var picker = window.GetVisualDescendants().OfType<ComboBox>().Single(c => c.Name == "ConnectionPicker");
        picker.SelectedItem = saved;
        await UntilAsync(() => vm.Host == args[0] && vm.Root == null);
        if (vm.AllowWrites || vm.AllowNetwork || vm.HasSavedPassword)
            throw new Exception("Saved profiles must not elevate access.");
        await ConnectHostAsync();
        vm.Root = args[1];
        vm.OpenRepository();
        await UntilAsync(() => vm.Connected && !vm.Busy);
        if (vm.Workspace.CanEdit || vm.Workspace.CanSync || vm.Workspace == repo)
            throw new Exception("Reconnecting reused an old workspace or its permissions.");
        vm.Workspace.SelectedViewIndex = 1;
        var readOnly = vm.Workspace.WorkingCopy;
        readOnly.SelectedUnstaged = new(new[] { readOnly.Unstaged.Single(x => x.Path == "file") });
        await UntilAsync(() => readOnly.DetailContext is DiffContext { Content: TextDiffContext });
        if (readOnly.DetailContext is not DiffContext { CanStageRemote: false, Content: TextDiffContext { Option.CanStageHunks: false } })
            throw new Exception("Read-only connections cannot stage hunks.");
        vm.Disconnect();
        vm.ForgetConnection();
        await UntilAsync(() => !vm.Busy && vm.SavedConnections.Count == 0);
        Environment.SetEnvironmentVariable("GIT_TRACE2_EVENT", previousTrace);
        if (File.Exists(traceFile) && new FileInfo(traceFile).Length > 0)
            throw new Exception("A remote view started Git on the desktop.");
        Console.WriteLine("Native SSH dialogs, settings, command palette, interactive rebase and amend passed without desktop Git.");
        var launcher = new Launcher(null);
        launcher.OpenSSH();
        launcher.OpenRepositoryInTab(args[1], null);
        var local = (Repository)launcher.ActivePage.Data;
        window.Content = new Views.LauncherPage { DataContext = launcher.ActivePage };
        local.SelectedViewIndex = 0;
        await UntilAsync(() => Visible<Views.CommitGraph>() && Visible<Views.RepositoryToolbar>() &&
            local.Histories.Commits.Count > 0 && local.CurrentBranch != null);
        if (!local.IsLocal || local.CurrentBranch.Head != repo.CurrentBranch.Head ||
            !local.Histories.Commits.Select(c => c.SHA).SequenceEqual(history.Commits.Select(c => c.SHA)))
            throw new Exception("Local and remote graphs diverged for the same repository.");
        await UntilAsync(() => local.Submodules.Count > 0 && local.Worktrees.Count > 0);
        if (local.Submodules.Single().Path != repo.Submodules.Single().Path || local.Submodules[0].SHA != repo.Submodules[0].SHA ||
            local.Submodules[0].Status != repo.Submodules[0].Status ||
            !local.Worktrees.Select(x => (x.FullPath, x.Branch, x.IsCurrent, x.IsLocked))
                .SequenceEqual(repo.Worktrees.Select(x => (x.FullPath, x.Branch, x.IsCurrent, x.IsLocked))))
            throw new Exception("SSH and local linked checkouts or gitlinks diverged.");
        local.Histories.SelectedCommits = [local.Histories.Commits[0], local.Histories.Commits[^1]];
        await UntilAsync(() => local.Histories.DetailContext is RevisionCompare cmp && HasChange(cmp.DiffContext, "new", "old"));
        Capture("local-compare");
        local.SelectedViewIndex = 1;
        await UntilAsync(() => Visible<Views.WorkingCopy>() && local.WorkingCopy.Unstaged.Any(c => c.Path == "file"));
        await Task.Delay(150);
        local.WorkingCopy.SelectedUnstaged = new(new[] { local.WorkingCopy.Unstaged.Single(x => x.Path == "file") });
        await UntilAsync(() => local.WorkingCopy.DetailContext is DiffContext { Content: TextDiffContext });
        Capture("local-working");
        window.Content = null;
        launcher.OpenSubRepository(launcher.ActivePage, Path.Combine(args[1], "nested"));
        if (launcher.ActiveWorkspace.Repositories.Count != 2 || launcher.Pages.Count != 3)
            throw new Exception("SSH tab corrupted the local workspace order.");
        launcher.CloseAll();
        Console.WriteLine("SSH path completion, linked worktrees, submodules, file history and local parity passed.");
        Console.WriteLine("Shared local and remote workspace, hunk, graph, comparison, files, search, stashes and read-only reconnect passed.");
        code = 0;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine(e);
    }
    finally
    {
        sshLauncher.CloseAll();
        window.Close();
        timeout.Cancel();
    }
});
Dispatcher.UIThread.MainLoop(timeout.Token);
return code;
