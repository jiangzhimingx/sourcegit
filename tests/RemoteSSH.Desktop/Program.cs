using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Fonts;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SourceGit;
using SourceGit.ViewModels;

SourceGit.Native.OS.SetupBasicDirectories();
AppBuilder.Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .WithInterFont()
    .ConfigureFonts(manager => manager.AddFontCollection(new EmbeddedFontCollection(
        new Uri("fonts:SourceGit"), new Uri("avares://SourceGit/Resources/Fonts"))))
    .SetupWithoutStarting();

var vm = new RemoteRepository(new RepositoryNode { Name = "Remote SSH", IsRepository = true })
{
    Host = args[0],
    Root = args[1],
    AllowWrites = true,
    Install = true,
};
var window = new Window
{
    Width = 1100,
    Height = 700,
    Content = new SourceGit.Views.RemoteRepository { DataContext = vm },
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

async Task UntilAsync(Func<bool> condition)
{
    for (int i = 0; i < 200; i++)
    {
        await Task.Delay(50);
        if (!string.IsNullOrEmpty(vm.Error))
            throw new Exception(vm.Error);
        if (condition())
            return;
    }
    throw new TimeoutException($"Loaded {vm.Commits.Count} commits, {vm.Selection.Count} selected. {vm.Subtitle}\n{vm.Preview}");
}

Dispatcher.UIThread.Post(async () =>
{
    try
    {
        window.Show();
        await Task.Delay(100);
        Capture("connect");
        vm.Connect();
        await UntilAsync(() => vm.Connected && !vm.Busy && vm.CanStage);
        Capture("working");
        if (!vm.HasHunks || vm.Hunks.Length < 2)
            throw new Exception("Expected a stageable hunk.");
        vm.SelectedHunk = 1;
        vm.Refresh();
        await UntilAsync(() => !vm.Busy && vm.CanStage);
        if (vm.SelectedHunk != 1)
            throw new Exception("Refresh changed hunk choice to the entire file.");
        await File.AppendAllTextAsync(Path.Combine(vm.Root, "file"), "different\n");
        vm.Refresh();
        await Task.Delay(1200);
        vm.Refresh();
        await Task.Delay(600);
        if (vm.SelectedHunk != -1 || vm.CanStage)
            throw new Exception("External edit implicitly selected the entire file.");
        vm.SelectedHunk = 0;
        if (!vm.CanStage)
            throw new Exception("Explicit file selection did not re-enable staging.");
        vm.ShowHistory();
        await UntilAsync(() => !vm.Busy && vm.History && vm.Selection.Count == 1 && vm.Preview?.Contains("+new") == true);
        Capture("history");
        var list = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.ItemsSource == vm.Commits);
        var last = list.ContainerFromIndex(vm.Commits.Count - 1);
        var point = last.TranslatePoint(new Point(10, 10), window).Value;
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.Control);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.Control);
        await UntilAsync(() => vm.CanSwap && vm.Preview?.Contains("+new") == true && vm.Preview.Contains("-old"));
        Capture("compare");
        vm.Swap();
        await UntilAsync(() => vm.Preview?.Contains("-new") == true);
        vm.CompareBase = vm.Commits[^1];
        vm.Search = "new";
        vm.ShowHistory();
        await UntilAsync(() => vm.Commits.Count == 1 && vm.Preview?.Contains("-middle") == true);
        vm.CompareWithBase(vm.Commits[0]);
        await UntilAsync(() => vm.Preview?.Contains("-old") == true && vm.Preview.Contains("+new"));
        vm.ShowWorking();
        await UntilAsync(() => vm.CanStage);
        vm.Disconnect();
        if (vm.Connected)
            throw new Exception("Disconnect failed.");
        var launcher = new Launcher(null);
        launcher.OpenSSH();
        launcher.OpenRepositoryInTab(args[1], null);
        launcher.OpenSubRepository(launcher.ActivePage, Path.Combine(args[1], "nested"));
        if (launcher.ActiveWorkspace.Repositories.Count != 2 || launcher.Pages.Count != 3)
            throw new Exception("SSH tab corrupted the local workspace order.");
        launcher.CloseAll();
        Console.WriteLine("Desktop working tree, history, Ctrl+click, swap and disconnect passed.");
        code = 0;
    }
    catch (Exception e)
    {
        Console.Error.WriteLine(e);
    }
    finally
    {
        vm.Close();
        window.Close();
        timeout.Cancel();
    }
});
Dispatcher.UIThread.MainLoop(timeout.Token);
return code;
