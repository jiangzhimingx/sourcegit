using System;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

using SourceGit.Contracts;

namespace SourceGit.Views
{
    // Server paths always use '/' regardless of the desktop's operating system.
    public class RemotePathBox : TextBox
    {
        public static readonly StyledProperty<ViewModels.RemoteRepository> RemoteProperty =
            AvaloniaProperty.Register<RemotePathBox, ViewModels.RemoteRepository>(nameof(Remote));

        public ViewModels.RemoteRepository Remote
        {
            get => GetValue(RemoteProperty);
            set => SetValue(RemoteProperty, value);
        }

        protected override Type StyleKeyOverride => typeof(TextBox);

        public RemotePathBox()
        {
            AddHandler(KeyDownEvent, OnPathKey, RoutingStrategies.Tunnel);
        }

        public void ShowFolders()
        {
            if (Remote?.Root == null)
                return;
            Focus();
            var text = Text ?? "";
            var end = text.LastIndexOf('/');
            _ = SuggestAsync(end < 0 ? Remote.Root.TrimEnd('/') + "/" : text[..(end + 1)], false, false);
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if (change.Property == TextProperty || change.Property == RemoteProperty || change.Property == IsVisibleProperty)
            {
                HideSuggestions();
                if (change.Property == TextProperty && !_accepting && IsFocused && Remote is { HasServer: true, Busy: false })
                    _ = SuggestAsync(Text, false, true);
            }
        }

        protected override void OnLostFocus(RoutedEventArgs e)
        {
            HideSuggestions();
            base.OnLostFocus(e);
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            HideSuggestions();
            base.OnDetachedFromVisualTree(e);
        }

        private async Task SuggestAsync(string input, bool tab, bool debounce)
        {
            var remote = Remote;
            var version = ++_version;
            if (remote == null || string.IsNullOrEmpty(input))
                return;
            if (debounce)
                await Task.Delay(180);
            if (version != _version || !IsFocused || !remote.HasServer)
                return;

            var path = input;
            if (!path.StartsWith('/') && path != "~" && !path.StartsWith("~/", StringComparison.Ordinal))
            {
                if (!remote.Connected)
                    return;
                path = remote.Root.TrimEnd('/') + "/" + path;
            }
            Reply result;
            try
            {
                result = await remote.CallAsync("server.complete", new Query { Path = path });
            }
            catch (Exception)
            {
                // A half-typed path may not exist. Browse/Open still report errors.
                return;
            }

            // The RPC stream is shared. Discard late results without canceling SSH.
            if (version != _version || !IsFocused || !remote.HasServer || result.Folders.Count == 0)
                return;
            if (tab && result.Text != null && result.Text != input)
            {
                Accept(result.Text);
                if (result.Folders.Count == 1)
                    return;
            }
            ShowSuggestions(result);
        }

        private void ShowSuggestions(Reply result)
        {
            if (_popup == null)
            {
                _list = new ListBox { MaxHeight = 240, Focusable = false };
                _list.AddHandler(PointerPressedEvent, OnSuggestionClick, RoutingStrategies.Tunnel);
                _popup = new Popup
                {
                    PlacementTarget = this,
                    Placement = PlacementMode.BottomEdgeAlignedLeft,
                    Child = new Border
                    {
                        Child = _list,
                        Background = this.FindResource("Brush.Popup") as IBrush,
                        BorderBrush = this.FindResource("Brush.PopupBorder") as IBrush,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                    },
                };
                ((ISetLogicalParent)_popup).SetParent(this);
            }

            _suggestions = result;
            _list.ItemsSource = result.Folders.ConvertAll(x => x.Name + "/");
            _list.SelectedIndex = -1;
            _popup.Width = Bounds.Width;
            _popup.IsOpen = true;
        }

        private void OnSuggestionClick(object sender, PointerPressedEventArgs e)
        {
            var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
            if (item == null || !e.GetCurrentPoint(item).Properties.IsLeftButtonPressed)
                return;
            e.Handled = true;
            AcceptFolder(_list.IndexFromContainer(item));
        }

        private void OnPathKey(object sender, KeyEventArgs e)
        {
            if (Remote == null || e.KeyModifiers != KeyModifiers.None)
                return;
            var visible = _popup?.IsOpen == true;
            if (visible && e.Key is Key.Down or Key.Up)
            {
                e.Handled = true;
                int count = _suggestions.Folders.Count;
                var index = _list.SelectedIndex;
                _list.SelectedIndex = e.Key == Key.Down ? (index + 1) % count : index <= 0 ? count - 1 : index - 1;
                _list.ScrollIntoView(_list.SelectedIndex);
            }
            else if (visible && e.Key is Key.Enter or Key.Tab && _list.SelectedIndex >= 0)
            {
                e.Handled = true;
                AcceptFolder(_list.SelectedIndex);
            }
            else if (e.Key == Key.Tab && !string.IsNullOrEmpty(Text))
            {
                e.Handled = true;
                _ = SuggestAsync(Text, true, false);
            }
            else if (e.Key == Key.Escape && visible)
            {
                e.Handled = true;
                HideSuggestions();
            }
            else if (e.Key == Key.Enter)
            {
                HideSuggestions();
            }
        }

        private void AcceptFolder(int index)
        {
            if (_suggestions != null && index >= 0 && index < _suggestions.Folders.Count)
                Accept(_suggestions.Root.TrimEnd('/') + "/" + _suggestions.Folders[index].Name + "/");
        }

        private void Accept(string value)
        {
            HideSuggestions();
            _accepting = true;
            SetCurrentValue(TextProperty, value);
            CaretIndex = value.Length;
            _accepting = false;
        }

        private void HideSuggestions()
        {
            _version++;
            if (_popup != null)
                _popup.IsOpen = false;
            _suggestions = null;
        }

        private Popup _popup;
        private ListBox _list;
        private int _version;
        private Reply _suggestions;
        private bool _accepting;
    }
}
