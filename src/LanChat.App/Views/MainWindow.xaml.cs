using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LanChat.App.Helpers;
using LanChat.App.ViewModels;

namespace LanChat.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private ScrollViewer? _scroller;
    private bool _atBottom = true;
    private ConversationVM? _wired;

    /// <summary>Set by App when the user really wants to quit (tray → Exit).</summary>
    public bool AllowClose { get; set; }

    private static readonly string[] QuickReactions = ["👍", "❤️", "😂", "😮", "😢", "🙏"];

    private static readonly string[] Emojis =
    [
        "😀", "😃", "😄", "😁", "😆", "😅", "🤣", "😂", "🙂", "😉", "😊", "😇", "🥰", "😍", "🤩", "😘", "😋", "😛", "😜", "🤪",
        "🤗", "🤭", "🤫", "🤔", "🤐", "😐", "😑", "😶", "😏", "😒", "🙄", "😬", "😌", "😔", "😪", "😴", "😷", "🤒", "🤕", "🤢",
        "🥵", "🥶", "😵", "🤯", "🤠", "🥳", "😎", "🤓", "🧐", "😕", "😟", "🙁", "😮", "😯", "😲", "😳", "🥺", "😦", "😧", "😨",
        "😰", "😥", "😢", "😭", "😱", "😖", "😣", "😞", "😓", "😩", "😫", "🥱", "😤", "😡", "😠", "🤬", "👍", "👎", "👌", "✌️",
        "🤞", "🤝", "🙏", "👏", "🙌", "👋", "💪", "👀", "🧠", "❤️", "🧡", "💛", "💚", "💙", "💜", "🖤", "💔", "💯", "✅", "❌",
        "⚠️", "❗", "❓", "⭐", "🔥", "✨", "🎉", "🎂", "🎁", "☕", "🍵", "🍕", "🍔", "🍰", "📌", "📎", "📁", "📄", "📊", "📅",
        "⏰", "💻", "🖥️", "🖨️", "📞", "📧", "🔒", "🔑", "💡", "🚀", "🏆", "👨‍💻", "👩‍💻", "🙋", "🤷", "🙆", "🙅", "💬", "👉", "👈",
    ];

    private readonly string _title;

    /// <param name="title">window title ("LanChat", or "LanChat — label" for test accounts).</param>
    /// <param name="tile">(index, count) from --tile: place side by side with the other test windows.</param>
    public MainWindow(MainViewModel vm, string title = "LanChat", (int I, int N)? tile = null)
    {
        _vm = vm;
        _title = title;
        DataContext = vm;
        InitializeComponent();
        Title = title;
        BuildEmojiPanel();

        vm.PropertyChanged += Vm_PropertyChanged;
        vm.UnreadChanged += UpdateBadge;
        Activated += (_, _) => vm.SetWindowActive(true);
        Deactivated += (_, _) => vm.SetWindowActive(false);
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) vm.SetWindowActive(false); };
        MessagesList.Loaded += (_, _) => _scroller ??= FindChild<ScrollViewer>(MessagesList);
        PreviewKeyDown += Window_PreviewKeyDown;

        if (tile is { } t) ApplyTile(t.I, t.N); else ApplyPlacement();
        SizeChanged += (_, _) => UpdateResponsive();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.Zoom) or nameof(MainViewModel.InfoOpen))
                Dispatcher.BeginInvoke(UpdateResponsive, DispatcherPriority.Loaded);
        };
        Loaded += (_, _) => { UpdateResponsive(); _vm.AskForEmployeeId(); };
    }

    // ───────────────────────── size, placement, zoom ─────────────────────────

    private bool _listAuto = true;

    /// <summary>Fits the window to this screen: restores the last placement if it is still visible,
    /// otherwise sizes to the work area (maximized on small laptop screens).</summary>
    private void ApplyPlacement()
    {
        var ui = _vm.Ui;
        var wa = SystemParameters.WorkArea;
        var vs = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        if (ui.ListWidth is { } lw) { ListColumn.Width = new GridLength(lw); _listAuto = false; }

        if (ui is { Left: { } l, Top: { } t, Width: { } w, Height: { } h } && w >= MinWidth && h >= MinHeight &&
            vs.IntersectsWith(new Rect(l + 40, t + 10, Math.Max(1, w - 80), 40)))
        {
            Left = l; Top = t;
            Width = Math.Min(w, vs.Width);
            Height = Math.Min(h, vs.Height);
            if (ui.Maximized) WindowState = WindowState.Maximized;
            return;
        }

        Width = Math.Max(MinWidth, Math.Min(1280, wa.Width * 0.92));
        Height = Math.Max(MinHeight, Math.Min(820, wa.Height * 0.92));
        Left = wa.Left + (wa.Width - Width) / 2;
        Top = wa.Top + (wa.Height - Height) / 2;
        if (wa.Width < 1300 || wa.Height < 740) WindowState = WindowState.Maximized;
    }

    /// <summary>Test windows: columns side by side when they fit, otherwise cascaded.</summary>
    private void ApplyTile(int i, int n)
    {
        var wa = SystemParameters.WorkArea;
        var col = wa.Width / n;
        if (col >= MinWidth)
        {
            Width = col; Height = wa.Height;
            Left = wa.Left + (i - 1) * col; Top = wa.Top;
            return;
        }
        Width = Math.Max(MinWidth, Math.Min(wa.Width, Math.Max(wa.Width * 0.62, 900)));
        Height = Math.Max(MinHeight, wa.Height * 0.86);
        var steps = Math.Max(1, n - 1);
        Left = wa.Left + (i - 1) * (wa.Width - Width) / steps;
        Top = wa.Top + (i - 1) * (wa.Height - Height) / steps;
    }

    private void SavePlacement()
    {
        var ui = _vm.Ui;
        var r = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (r.Width > 0 && r.Height > 0 && !double.IsInfinity(r.Left))
        {
            ui.Left = r.Left; ui.Top = r.Top; ui.Width = r.Width; ui.Height = r.Height;
        }
        ui.Maximized = WindowState == WindowState.Maximized;
        ui.ListWidth = _listAuto ? null : ListColumn.ActualWidth;
        ui.Save();
    }

    /// <summary>Chat list width follows the window; the info drawer floats over the chat when space is short.</summary>
    private void UpdateResponsive()
    {
        var width = Root.ActualWidth; // layout units (already divided by the zoom)
        if (width <= 0) return;
        if (_listAuto) ListColumn.Width = new GridLength(Math.Clamp(width * 0.30, 280, 420));
        var chatWidth = width - 64 - ListColumn.ActualWidth;
        var overlay = chatWidth < 390 + 420;
        Grid.SetColumn(InfoDrawer, overlay ? 3 : 4);
        InfoDrawer.HorizontalAlignment = overlay ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        InfoDrawer.Width = Math.Clamp(chatWidth - 40, 300, 390);
        InfoDrawer.Effect = overlay ? new DropShadowEffect { BlurRadius = 16, ShadowDepth = 0, Opacity = 0.25 } : null;
    }

    private void Link_RequestNavigate(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        Fmt.OpenShell(e.Uri.AbsoluteUri);
        e.Handled = true;
    }

    private void ListSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        _listAuto = false;
        UpdateResponsive();
        SavePlacement();
    }

    private void Cloud_Click(object sender, RoutedEventArgs e) => _vm.IsSettings = true;

    // ───────────────────────── window lifecycle ─────────────────────────

    protected override void OnClosing(CancelEventArgs e)
    {
        _vm.Current?.SaveDraft();
        SavePlacement();
        if (!AllowClose && _vm.Node.Settings.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            _vm.SetWindowActive(false);
            ((App)Application.Current).ShowTrayHintOnce();
            return;
        }
        base.OnClosing(e);
    }

    public void BringToFront()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (EmojiPopup.IsOpen) EmojiPopup.IsOpen = false;
            else if (_vm.Current?.HasReplyOrEdit == true) _vm.Current.CancelReplyEditCommand.Execute(null);
            else if (_vm.InfoOpen) _vm.InfoOpen = false;
            else _vm.CloseChatCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _vm.Panel = SidePanel.Chats;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.OemPlus or Key.Add)
        {
            _vm.StepZoom(+1);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.OemMinus or Key.Subtract)
        {
            _vm.StepZoom(-1);
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.D0 or Key.NumPad0)
        {
            _vm.SetZoom(null);
            e.Handled = true;
        }
    }

    // ───────────────────────── conversation wiring ─────────────────────────

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.Current)) return;
        if (_wired is not null)
        {
            _wired.RowsUpdated -= OnRowsUpdated;
            _wired.FocusComposer -= FocusComposer;
            _wired.ScrollRequested -= ScrollToRow;
        }
        _wired = _vm.Current;
        if (_wired is null) return;
        _wired.RowsUpdated += OnRowsUpdated;
        _wired.FocusComposer += FocusComposer;
        _wired.ScrollRequested += ScrollToRow;
        _atBottom = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            ScrollToBottom();
            FocusComposer();
        });
    }

    private void OnRowsUpdated(bool mine)
    {
        if (mine || _atBottom) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ScrollToBottom);
        _vm.OnRowsUpdated();
    }

    private void FocusComposer()
    {
        Composer.Focus();
        Composer.CaretIndex = Composer.Text.Length;
    }

    private void ScrollToBottom()
    {
        _scroller ??= FindChild<ScrollViewer>(MessagesList);
        if (_scroller is null) return;
        _scroller.ScrollToEnd();
        // virtualised extents settle after a layout pass; nudge once more
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => _scroller.ScrollToEnd());
        _atBottom = true;
    }

    private void ScrollToRow(string id)
    {
        var row = _vm.Current?.Rows.FirstOrDefault(r => r.Key == id);
        if (row is null) return;
        MessagesList.ScrollIntoView(row);
        MessagesList.SelectedItem = row;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (MessagesList.ItemContainerGenerator.ContainerFromItem(row) is ListBoxItem item)
            {
                var flash = new System.Windows.Media.Animation.DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(900));
                item.BeginAnimation(OpacityProperty, flash);
            }
        });
    }

    private void Messages_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _scroller ??= e.OriginalSource as ScrollViewer;
        if (_scroller is null) return;
        _atBottom = _scroller.VerticalOffset >= _scroller.ScrollableHeight - 40;
        ScrollDownButton.Visibility = _atBottom ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ScrollDown_Click(object sender, RoutedEventArgs e) => ScrollToBottom();

    // ───────────────────────── composer ─────────────────────────

    private void Composer_KeyDown(object sender, KeyEventArgs e)
    {
        var conv = _vm.Current;
        if (conv is null) return;
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            e.Handled = true;
            conv.SendCommand.Execute(null);
        }
        else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (Clipboard.ContainsFileDropList())
            {
                e.Handled = true;
                var files = Clipboard.GetFileDropList().Cast<string>().ToList();
                if (ConfirmSend(files.Count)) _ = conv.SendFiles(files);
            }
            else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img)
            {
                e.Handled = true;
                var path = SaveClipboardImage(img);
                if (path is not null && ConfirmSend(1, "Send the pasted image?")) _ = conv.SendFiles([path]);
            }
        }
        else if (e.Key == Key.Up && Composer.Text.Length == 0)
        {
            var last = conv.Rows.OfType<MessageVM>().LastOrDefault(m => m.IsMine && m.CanEdit);
            if (last is not null) { e.Handled = true; conv.Edit(last); }
        }
    }

    private bool ConfirmSend(int count, string? text = null) =>
        MessageBox.Show(this, text ?? $"Send {count} file(s) to {_vm.Current?.Title}?", "Send", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;

    private string? SaveClipboardImage(BitmapSource img)
    {
        try
        {
            var dir = Path.Combine(_vm.Node.Options.DataDir, "cache", "pasted");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"Image {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(img));
            using var fs = File.Create(path);
            enc.Save(fs);
            return path;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not read the clipboard image: " + ex.Message, "LanChat");
            return null;
        }
    }

    private void BuildEmojiPanel()
    {
        foreach (var em in Emojis)
        {
            var b = new Button
            {
                Content = new TextBlock { Text = em, FontFamily = (FontFamily)FindResource("F.Emoji"), FontSize = 22 },
                Width = 44, Height = 42, Style = (Style)FindResource("IconButton"), Tag = em,
            };
            b.Click += (_, _) => InsertEmoji(em);
            EmojiPanel.Children.Add(b);
        }
    }

    private void InsertEmoji(string em)
    {
        var idx = Composer.CaretIndex;
        Composer.Text = Composer.Text.Insert(idx, em);
        Composer.CaretIndex = idx + em.Length;
        Composer.Focus();
    }

    private void Emoji_Click(object sender, RoutedEventArgs e) => EmojiPopup.IsOpen = !EmojiPopup.IsOpen;

    private void Messages_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) && _vm.Current?.CanPost == true ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Messages_Drop(object sender, DragEventArgs e)
    {
        if (_vm.Current is not { CanPost: true } conv || e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        if (ConfirmSend(files.Length)) _ = conv.SendFiles(files);
    }

    // ───────────────────────── left panel ─────────────────────────

    private void Users_Click(object sender, RoutedEventArgs e) => _vm.IsUsers = true;
    private void NewGroup_Click(object sender, RoutedEventArgs e) => _vm.IsNewGroup = true;
    private void Profile_Click(object sender, RoutedEventArgs e) => _vm.IsSettings = true;
    private void SettingsPhoto_Click(object sender, MouseButtonEventArgs e) => _vm.Settings.ChangePhotoCommand.Execute(null);
    private void GroupIcon_Click(object sender, MouseButtonEventArgs e) => _vm.NewGroup.PickIconCommand.Execute(null);

    /// <summary>Click shows the profile (list selection); double-click opens the chat.</summary>
    private void UserItem_Down(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && (sender as FrameworkElement)?.Tag is UserItemVM u) { _vm.OpenUserChat(u.Uid); e.Handled = true; }
    }

    private void ViewProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Current?.PeerUid is { } uid) _vm.ShowProfile(uid);
    }

    private void Pick_Toggle(object sender, MouseButtonEventArgs e)
    {
        if (IsInside<CheckBox>(e.OriginalSource as DependencyObject)) return;
        if ((sender as FrameworkElement)?.Tag is PickVM p) p.IsChecked = !p.IsChecked;
    }

    private void ChatItem_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not ChatItemVM c) return;
        var menu = new ContextMenu();
        Add(menu, "Open chat", "\uE8BD", () => _vm.OpenConversation(c.Id));
        Add(menu, c.Pinned ? "Unpin chat" : "Pin chat", c.Pinned ? "\uE77A" : "\uE718", () => _vm.TogglePin(c));
        Add(menu, c.Muted ? "Unmute notifications" : "Mute notifications", c.Muted ? "\uE767" : "\uE74F", () => _vm.ToggleMute(c));
        if (c.HasUnread) Add(menu, "Mark as read", "\uE8FB", () => _vm.MarkChatRead(c));
        menu.Items.Add(new Separator());
        Add(menu, "Clear chat", "\uE894", () =>
        {
            if (MessageBox.Show(this, $"Clear all messages in \"{c.Title}\" on this computer?", "Clear chat", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
            _vm.Node.ClearChat(c.Id);
            if (_vm.Current?.Id == c.Id) _vm.Current.Load();
        });
        Show(menu, sender);
        e.Handled = true;
    }

    private void UserItem_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not UserItemVM u) return;
        var menu = new ContextMenu();
        Add(menu, "Message", "\uE8BD", () => _vm.OpenUserChat(u.Uid));
        Add(menu, "View profile", "\uE77B", () => _vm.SelectedUser = u);
        Add(menu, "Copy name", "\uE8C8", () => Clipboard.SetText(u.Name));
        menu.Items.Add(new Separator());
        Add(menu, u.Blocked ? "Unblock" : "Block", u.Blocked ? "\uE785" : "\uE8F8", () => { _vm.SetBlocked(u, !u.Blocked); _vm.RefreshUsers(); }, danger: !u.Blocked);
        Show(menu, sender);
        e.Handled = true;
    }

    // ───────────────────────── conversation header / info ─────────────────────────

    private void Info_Click(object sender, RoutedEventArgs e) => _vm.ToggleInfoCommand.Execute(null);

    private void InfoAvatar_Click(object sender, MouseButtonEventArgs e)
    {
        if (_vm.Current is { IsGroup: true, IsAdmin: true } c) c.ChangeGroupIconCommand.Execute(null);
    }

    private void ChatMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_vm.Current is not { } c) return;
        var menu = new ContextMenu();
        Add(menu, c.InfoTitle, "", () => _vm.ToggleInfoCommand.Execute(null));
        Add(menu, c.MuteText, c.Muted ? "\uE767" : "\uE74F", () => c.ToggleMuteCommand.Execute(null));
        Add(menu, "Clear chat", "", () => c.ClearChatCommand.Execute(null));
        if (c.IsGroup && c.IsAdmin) Add(menu, "Add members", "", () => c.AddMembersCommand.Execute(null));
        if (c.CanLeave) Add(menu, "Exit group", "", () => c.LeaveCommand.Execute(null));
        if (!c.IsGroup) Add(menu, c.BlockText, "", () => c.ToggleBlockCommand.Execute(null));
        Add(menu, "Close chat", "", () => _vm.CloseChatCommand.Execute(null));
        menu.PlacementTarget = MoreButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void Member_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MemberVM { IsMe: false } m) _vm.Current?.MessageMember(m);
    }

    private void Member_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MemberVM m || m.IsMe || _vm.Current is not { } c) return;
        var menu = new ContextMenu();
        Add(menu, $"Message {m.Name}", "", () => c.MessageMember(m));
        Add(menu, "View profile", "\uE77B", () => _vm.ShowProfile(m.Uid));
        if (c.IsAdmin)
        {
            Add(menu, m.Admin ? "Dismiss as admin" : "Make group admin", "", () => c.SetAdmin(m, !m.Admin));
            Add(menu, $"Remove {m.Name}", "", () => c.RemoveMember(m));
        }
        Show(menu, sender);
        e.Handled = true;
    }

    // ───────────────────────── messages ─────────────────────────

    private void Quote_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string id) _vm.Current?.ScrollToMessage(id);
        e.Handled = true;
    }

    private void File_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MessageVM m && !m.Deleted) _vm.Current?.OpenFile(m);
        e.Handled = true;
    }

    /// <summary>"Open" on a file card: the built-in viewer (other kinds open in their default app).</summary>
    private void FileOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is MessageVM { Deleted: false } m) _vm.Current?.OpenFile(m);
        e.Handled = true;
    }

    /// <summary>Second button on a file card: Download, then "Open in Excel/Word/…" (or Show in folder).</summary>
    private void FileAction_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as FrameworkElement)?.Tag is not MessageVM m || m.Deleted || _vm.Current is not { } c) return;
        if (!m.Complete || !m.Saved) { c.DownloadToFolder(m); return; }
        if (m.ActionGlyph == "") c.ShowInFolder(m);
        else c.OpenExternal(m, _vm.Node.GetSavedCopy(m.Id), false);
    }

    /// <summary>Right-click on the empty part of the chat (not on a message).</summary>
    private void MessagesArea_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || _vm.Current is not { } c || IsInside<System.Windows.Controls.Primitives.TextBoxBase>(e.OriginalSource as DependencyObject)) return;
        var menu = new ContextMenu();
        if (c.CanPost)
        {
            Add(menu, "Attach files…", "", () => c.AttachCommand.Execute(null));
            Add(menu, "Emoji", "", () => EmojiPopup.IsOpen = true);
            if (Clipboard.ContainsFileDropList() || Clipboard.ContainsImage() || Clipboard.ContainsText())
                Add(menu, "Paste", "", PasteIntoChat);
            menu.Items.Add(new Separator());
        }
        Add(menu, c.InfoTitle, "", () => _vm.ToggleInfoCommand.Execute(null));
        Add(menu, "Scroll to latest", "", ScrollToBottom);
        Add(menu, c.MuteText, c.Muted ? "" : "", () => c.ToggleMuteCommand.Execute(null));
        menu.Items.Add(new Separator());
        Add(menu, "Clear chat", "", () => c.ClearChatCommand.Execute(null), danger: true);
        Add(menu, "Close chat", "", () => _vm.CloseChatCommand.Execute(null));
        Show(menu, sender);
        e.Handled = true;
    }

    private void PasteIntoChat()
    {
        if (_vm.Current is not { } conv) return;
        if (Clipboard.ContainsFileDropList())
        {
            var files = Clipboard.GetFileDropList().Cast<string>().ToList();
            if (ConfirmSend(files.Count)) _ = conv.SendFiles(files);
        }
        else if (Clipboard.ContainsImage() && Clipboard.GetImage() is { } img)
        {
            if (SaveClipboardImage(img) is { } path && ConfirmSend(1, "Send the pasted image?")) _ = conv.SendFiles([path]);
        }
        else if (Clipboard.ContainsText())
        {
            InsertEmoji(Clipboard.GetText());
        }
    }

    /// <summary>Right-click on the background of the chat list / users panel.</summary>
    private void LeftPanel_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || IsInside<System.Windows.Controls.Primitives.TextBoxBase>(e.OriginalSource as DependencyObject)) return;
        var menu = new ContextMenu();
        Add(menu, "New chat", "", () => _vm.IsUsers = true);
        Add(menu, "New group", "", () => _vm.IsNewGroup = true);
        menu.Items.Add(new Separator());
        Add(menu, "Show all chats", "", () => { _vm.IsChats = true; _vm.FilterAll = true; });
        Add(menu, "Show unread chats", "", () => { _vm.IsChats = true; _vm.FilterUnread = true; });
        Add(menu, "All users", "", () => _vm.IsUsers = true);
        menu.Items.Add(new Separator());
        Add(menu, "Settings", "", () => _vm.IsSettings = true);
        Show(menu, sender);
        e.Handled = true;
    }

    private void Bubble_RightClick(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MessageVM m || _vm.Current is not { } c) return;
        var menu = new ContextMenu();
        if (!m.Deleted)
        {
            if (c.CanPost)
            {
                var bar = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (var em in QuickReactions)
                {
                    var b = new Button
                    {
                        Content = new TextBlock { Text = em, FontFamily = (FontFamily)FindResource("F.Emoji"), FontSize = 20 },
                        Width = 38, Height = 38, Style = (Style)FindResource("IconButton"),
                        Background = m.MyReaction == em ? (Brush)FindResource("B.ChipOn") : Brushes.Transparent,
                        ToolTip = m.MyReaction == em ? "Remove reaction" : null,
                    };
                    b.Click += (_, _) => { menu.IsOpen = false; c.React(m, em); };
                    bar.Children.Add(b);
                }
                menu.Items.Add(new MenuItem { Header = bar, StaysOpenOnClick = true, Padding = new Thickness(10, 2, 10, 2), Style = (Style)FindResource("PlainMenuItem") });
                menu.Items.Add(new Separator());
                Add(menu, "Reply", "", () => c.Reply(m));
            }
            if (m.HasText) Add(menu, "Copy", "", () => c.Copy(m));
            Add(menu, "Forward", "", () => c.Forward(m, this));
            if (m.HasFile)
            {
                if (m.Complete)
                {
                    var app = LanChat.Docs.DocTypes.AppName(m.FileName ?? "");
                    if (m.CanPreview) Add(menu, "Open", "\uE8E5", () => c.OpenFile(m));
                    Add(menu, app == "default app" ? "Open in default app" : $"Open in {app}", "\uE8A7", () => c.OpenExternal(m, null, false));
                    Add(menu, "Open with…", "\uE7AC", () => c.OpenExternal(m, null, true));
                    Add(menu, m.Saved ? "Downloaded to Downloads folder ✓" : "Download to Downloads folder", "\uE896", () => c.DownloadToFolder(m));
                    Add(menu, "Save as…", "\uE74E", () => c.SaveFile(m));
                    Add(menu, "Show in folder", "\uE838", () => c.ShowInFolder(m));
                }
                else
                {
                    Add(menu, "Download to Downloads folder", "\uE896", () => c.DownloadToFolder(m));
                    Add(menu, "Download (keep in LanChat only)", "\uE8B7", () => c.Download(m));
                }
            }
            if (m.CanEdit && c.CanPost) Add(menu, "Edit", "", () => c.Edit(m));
            if (m.IsMine) Add(menu, "Message info", "", () => c.Info(m, this));
            menu.Items.Add(new Separator());
        }
        Add(menu, "Delete for me", "", () => c.DeleteForMe(m));
        if (m.CanDeleteForEveryone && !m.Deleted && c.CanPost)
            Add(menu, "Delete for everyone", "", () => c.DeleteForEveryone(m), danger: true);
        Show(menu, sender);
        e.Handled = true;
    }

    // ───────────────────────── taskbar badge ─────────────────────────

    private void UpdateBadge(int unread)
    {
        if (TaskbarItemInfo is null) return;
        TaskbarItemInfo.Overlay = unread > 0 ? BadgeImage(unread) : null;
        Title = unread > 0 ? $"({unread}) {_title}" : _title;
        if (unread > 0 && !IsActive) Flash();
    }

    private static ImageSource BadgeImage(int count)
    {
        var text = count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawEllipse(ThemeManager.Brush("B.Badge"), null, new Point(16, 16), 16, 16);
            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                text.Length > 2 ? 11 : 16, ThemeManager.Brush("B.OnPrimary"), 1.0);
            dc.DrawText(ft, new Point(16 - ft.Width / 2, 16 - ft.Height / 2));
        }
        var bmp = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(dv);
        bmp.Freeze();
        return bmp;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    private void Flash()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !IsVisible) return;
        var info = new FLASHWINFO { cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(), hwnd = hwnd, dwFlags = 2 | 0xC, uCount = 3 };
        FlashWindowEx(ref info); // FLASHW_TRAY | FLASHW_TIMERNOFG
    }

    // ───────────────────────── helpers ─────────────────────────

    private void Add(ContextMenu menu, string header, string glyph, Action action, bool danger = false)
    {
        var icon = new TextBlock { Text = glyph, Style = (Style)FindResource("MenuGlyph") };
        var item = new MenuItem { Header = header, Icon = icon };
        if (danger)
        {
            item.SetResourceReference(ForegroundProperty, "B.Danger");
            icon.SetResourceReference(TextBlock.ForegroundProperty, "B.Danger");
        }
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    private static void Show(ContextMenu menu, object sender)
    {
        menu.PlacementTarget = sender as UIElement;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private static bool IsInside<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null)
        {
            if (d is T) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }

    public static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T t) return t;
            if (FindChild<T>(child) is { } found) return found;
        }
        return null;
    }
}
