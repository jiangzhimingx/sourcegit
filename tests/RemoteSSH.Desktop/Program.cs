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
        vm.SelectedFolder = vm.Folders.Single(f => f.Name == Path.GetFileName(args[1]));
        vm.EnterFolder();
        await UntilAsync(() => !vm.Busy && vm.Root == args[1] && vm.Folders.Any(f => f.Name == "nested"));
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
            repo.Tags.Single().SHA != history.Commits[^1].SHA || repo.StashesCount != 1)
            throw new Exception("Missing remote branches, tags or stashes.");

        repo.SelectedViewIndex = 1;
        await UntilAsync(() => Visible<Views.WorkingCopy>() && Visible<Views.RepositoryToolbar>());
        working.SelectedUnstaged = new(new[] { working.Unstaged.Single(x => x.Path == "file") });
        await UntilAsync(() => Patch()?.CanStageRemote == true && Visible<Views.DiffView>());
        Capture("working");
        var reviewed = Patch();
        var text = (TextDiffContext)reviewed.Content;
        var (start, end) = text.FindRangeByIndex(text.Data.Lines, 1);
        var chunk = new TextDiffSelectedChunk(0, 80, start, end, true, false);
        if (!text.Option.CanStageHunks || text.Option.CanDiscard || text.RemoteHunkIndex(chunk) != 0 ||
            text.RemoteHunkIndex(chunk with { StartIdx = start + 1 }) != null)
            throw new Exception("Expected an exact Git hunk, without local patch actions.");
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
        local.Histories.SelectedCommits = [local.Histories.Commits[0], local.Histories.Commits[^1]];
        await UntilAsync(() => local.Histories.DetailContext is RevisionCompare cmp && HasChange(cmp.DiffContext, "new", "old"));
        Capture("local-compare");
        local.SelectedViewIndex = 1;
        await UntilAsync(() => Visible<Views.WorkingCopy>() && local.WorkingCopy.Unstaged.Any(c => c.Path == "file"));
        local.WorkingCopy.SelectedUnstaged = new(new[] { local.WorkingCopy.Unstaged.Single(x => x.Path == "file") });
        await UntilAsync(() => local.WorkingCopy.DetailContext is DiffContext { Content: TextDiffContext });
        Capture("local-working");
        window.Content = null;
        launcher.OpenSubRepository(launcher.ActivePage, Path.Combine(args[1], "nested"));
        if (launcher.ActiveWorkspace.Repositories.Count != 2 || launcher.Pages.Count != 3)
            throw new Exception("SSH tab corrupted the local workspace order.");
        launcher.CloseAll();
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
