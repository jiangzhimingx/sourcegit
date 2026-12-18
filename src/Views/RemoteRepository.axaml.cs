using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;

using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace SourceGit.Views
{
    public partial class RemoteRepository : UserControl
    {
        public RemoteRepository()
        {
            InitializeComponent();
        }

        private void OnDownloadServer(object sender, RoutedEventArgs e)
        {
            Native.OS.OpenBrowser("https://github.com/jiangzhimingx/sourcegit/releases");
        }

        private async void OnSelectServer(object sender, RoutedEventArgs e)
        {
            if (TopLevel.GetTopLevel(this) is not { } window || DataContext is not ViewModels.RemoteRepository vm)
                return;

            var selected = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = vm.DetectedServer?.FileName,
                AllowMultiple = false,
            });
            if (selected.Count == 1)
                vm.ServerFile = selected[0].TryGetLocalPath();
        }

        private void OnSkip(object sender, RoutedEventArgs e)
            => (DataContext as ViewModels.RemoteRepository)?.RequestAction("skip");

        private void OnContinue(object sender, RoutedEventArgs e)
            => (DataContext as ViewModels.RemoteRepository)?.RequestAction("continue");

        private void OnAbort(object sender, RoutedEventArgs e)
            => (DataContext as ViewModels.RemoteRepository)?.RequestAction("abort");
    }

    public class RemoteDiff : TextEditor
    {
        private class Highlight : DocumentColorizingTransformer
        {
            protected override void ColorizeLine(DocumentLine line)
            {
                if (line.Length == 0)
                    return;
                var brush = CurrentContext.Document.GetCharAt(line.Offset) switch
                {
                    '+' => "Brush.Diff.AddedBG",
                    '-' => "Brush.Diff.DeletedBG",
                    '@' => "Brush.AccentHovered",
                    _ => null,
                };
                if (brush != null && Application.Current.FindResource(brush) is IBrush background)
                    ChangeLinePart(line.Offset, line.EndOffset, x => x.TextRunProperties.SetBackgroundBrush(background));
            }
        }

        public static readonly StyledProperty<string> PatchProperty =
            AvaloniaProperty.Register<RemoteDiff, string>(nameof(Patch));

        public string Patch
        {
            get => GetValue(PatchProperty);
            set => SetValue(PatchProperty, value);
        }

        protected override Type StyleKeyOverride => typeof(TextEditor);

        public RemoteDiff()
        {
            IsReadOnly = true;
            Options.EnableHyperlinks = false;
            Options.EnableEmailHyperlinks = false;
            TextArea.TextView.LineTransformers.Add(new Highlight());
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == PatchProperty)
            {
                Text = Patch ?? "";
                ScrollToHome();
            }
        }
    }
}
