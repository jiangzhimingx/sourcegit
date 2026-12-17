using System;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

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

        private void OnCommitContextRequested(object sender, ContextRequestedEventArgs e)
        {
            if (sender is not Control { DataContext: Contracts.Revision revision } row ||
                DataContext is not ViewModels.RemoteRepository vm)
                return;

            var menu = new ContextMenu();
            var select = new MenuItem { Header = App.Text("RemoteSSH.Pin", revision.ShortId) };
            select.Click += (_, _) => vm.CompareBase = revision;
            menu.Items.Add(select);
            if (vm.CompareBase != null && vm.CompareBase.Oid != revision.Oid)
            {
                var compare = new MenuItem { Header = App.Text("RemoteSSH.CompareWith", vm.CompareBase.ShortId, revision.ShortId) };
                compare.Click += (_, _) => vm.CompareWithBase(revision);
                menu.Items.Add(compare);
            }
            menu.Open(row);
            e.Handled = true;
        }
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
