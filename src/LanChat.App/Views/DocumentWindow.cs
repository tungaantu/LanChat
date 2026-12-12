using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using LanChat.App.Helpers;
using LanChat.Core.Engine;
using LanChat.Docs;
using LanChat.Docs.Print;

namespace LanChat.App.Views;

/// <summary>What the document window needs from the chat the file came from.</summary>
public interface IDocumentHost
{
    string FileName { get; }
    string Subtitle { get; }
    string ChatTitle { get; }
    bool CanSendHere { get; }
    /// <summary>The file was sent by me (the primary button then reads "Send to …" instead of "Send back to …").</summary>
    bool IsMine { get; }
    bool IsGroup { get; }
    string DownloadsDir { get; }
    /// <summary>The received file saved to the Downloads folder (once); null if that failed.</summary>
    string? SaveOriginal();
    /// <summary>Sends a file into the same chat, as a reply to the original message.</summary>
    Task SendHereAsync(string path);
    /// <summary>Lets the user pick chats or people; sends the edited copy, or forwards the original when there is none.</summary>
    Task SendToAsync(Window owner, string? editedPath);
    /// <summary>Opens a file in Word/Excel/… (or the "Open with" dialog) and offers to send it back when it is saved there.</summary>
    void OpenExternally(string path, bool chooseApp);
}

/// <summary>
/// Built-in viewer/editor with an Office-style ribbon: PDF (Windows' PDF engine), Word (.docx), Excel (.xlsx) and
/// CSV grids, text and images. Edits are saved as "name (edited).ext" in the Downloads\LanChat folder and can be
/// sent back to the chat they came from or to other people and groups; the received file itself is never changed.
/// <para>Partial files: Ribbon (controls, find bar, colour pickers), Word, Sheet, Pdf, TextImage.</para>
/// </summary>
public sealed partial class DocumentWindow : Window
{
    private readonly IDocumentHost _host;
    private readonly string _source;
    private readonly DocKind _kind;
    private readonly Color _accentColor;
    private readonly SolidColorBrush _accent;
    private readonly List<IDisposable> _owned = [];
    private readonly Border _banner;
    private readonly TextBlock _bannerText;
    private readonly StackPanel _tools = new();
    private readonly ContentControl _body = new() { Focusable = false };
    private readonly TextBlock _status = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly StackPanel _statusRight = new() { Orientation = Orientation.Horizontal };
    private readonly Button _save, _print, _sendBack, _sendTo;
    private string? _savedPath;
    private bool _dirty;
    private bool _editable;
    private Func<string, Task>? _saver;
    private Func<PrintJob>? _printJob;
    private Action<double>? _zoomer;
    private double _zoom = 1;

    private DocumentWindow(Window? owner, IDocumentHost host, string source)
    {
        _host = host;
        _source = source;
        _kind = DocTypes.Detect(source);
        _accentColor = (Color)ColorConverter.ConvertFromString(AppColor(_kind));
        _accent = new SolidColorBrush(_accentColor);
        _accent.Freeze();
        Owner = owner is { IsLoaded: true } ? owner : null;
        Style = (Style)Application.Current.FindResource("WindowBase");
        Title = host.FileName + " — LanChat";
        Icon = owner?.Icon;
        // Fit the screen (at 150 % scaling a 1080p work area is only ~670 DIP tall).
        var wa = SystemParameters.WorkArea;
        MinWidth = Math.Min(640, wa.Width);
        MinHeight = Math.Min(420, wa.Height);
        Width = Math.Max(MinWidth, Math.Min(1180, wa.Width - 24));
        Height = Math.Max(MinHeight, Math.Min(860, wa.Height - 16));
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        Loaded += (_, _) =>
        {
            // CenterOwner can push the window past the screen edge when the owner sits near it.
            if (WindowState != WindowState.Normal) return;
            // WorkArea is the primary screen only: leave windows on other monitors alone.
            if (Owner is { } o && !wa.Contains(new Point(o.Left + o.ActualWidth / 2, o.Top + o.ActualHeight / 2))) return;
            Left = Math.Max(wa.Left, Math.Min(Left, wa.Right - ActualWidth));
            Top = Math.Max(wa.Top, Math.Min(Top, wa.Bottom - ActualHeight));
        };
        SetResourceReference(BackgroundProperty, "B.Canvas");

        _save = BandButton("", "Save", "Save a copy in the Downloads\\LanChat folder (Ctrl+S)", async () => await SaveAsync());
        _save.Visibility = Visibility.Collapsed;
        _save.IsEnabled = false;
        _print = BandButton("", "Print", "Print (Ctrl+P)", ShowPrint);
        _print.Visibility = Visibility.Collapsed;
        _sendBack = new Button { Style = (Style)Application.Current.FindResource("BandPrimary"), Tag = _accent, Margin = new Thickness(8, 0, 0, 0), MaxWidth = 300 };
        _sendBack.Click += async (_, _) => await SendHere();
        _sendTo = new Button
        {
            Style = (Style)Application.Current.FindResource("BandOutline"), Margin = new Thickness(6, 0, 0, 0),
            Content = IconLabel("", "Send to…", 14),
            ToolTip = "Send to other people or groups (your edited copy, or the original file if you haven't changed it)",
        };
        AutomationName(_sendTo, "Send to");
        _sendTo.Click += async (_, _) => await SendTo();

        _bannerText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
        _bannerText.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
        _banner = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(16, 7, 16, 7), Visibility = Visibility.Collapsed, Child = _bannerText };
        _banner.SetResourceReference(Border.BackgroundProperty, "B.Banner");
        _banner.SetResourceReference(Border.BorderBrushProperty, "B.BannerBorder");

        var root = new DockPanel();
        var band = Band();
        DockPanel.SetDock(band, Dock.Top);
        root.Children.Add(band);
        DockPanel.SetDock(_ribbonPanel, Dock.Top);
        root.Children.Add(_ribbonPanel);
        DockPanel.SetDock(_banner, Dock.Top);
        root.Children.Add(_banner);
        DockPanel.SetDock(_tools, Dock.Top);
        root.Children.Add(_tools);
        var status = new DockPanel { Height = 30 };
        status.SetResourceReference(Panel.BackgroundProperty, "B.Surface");
        DockPanel.SetDock(_statusRight, Dock.Right);
        status.Children.Add(_statusRight);
        status.Children.Add(_status);
        _status.Margin = new Thickness(14, 0, 8, 0);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "B.Muted");
        _status.FontSize = 12;
        var statusBorder = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = status };
        statusBorder.SetResourceReference(Border.BorderBrushProperty, "B.Divider");
        DockPanel.SetDock(statusBorder, Dock.Bottom);
        root.Children.Add(statusBorder);
        root.Children.Add(_body);
        Content = root;

        _body.Content = Centered("Opening…");
        UpdateSendButtons();
        Loaded += async (_, _) => await LoadAsync();
        PreviewKeyDown += OnKeys;
        PreviewMouseWheel += (_, e) =>
        {
            if (_zoomer is null || Keyboard.Modifiers != ModifierKeys.Control) return;
            Zoom(e.Delta > 0 ? _zoom * 1.1 : _zoom / 1.1);
            e.Handled = true;
        };
    }

    public static void Show(Window? owner, IDocumentHost host, string source) => new DocumentWindow(owner, host, source).Show();

    /// <summary>Office colours: Word blue, Excel green, PDF red, text teal, images purple.</summary>
    private static string AppColor(DocKind kind) => kind switch
    {
        DocKind.Word => "#2B579A",
        DocKind.Sheet or DocKind.Csv => "#217346",
        DocKind.Pdf => "#B7472A",
        DocKind.Text => "#00796B",
        DocKind.Image => "#6A4FD8",
        _ => "#54656F",
    };

    // ───────────────────────── chrome ─────────────────────────

    private static SolidColorBrush Brush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    private static FrameworkElement Centered(string text)
    {
        var t = new TextBlock
        {
            Text = text, FontSize = 15, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(40), MaxWidth = 560,
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, "B.Muted");
        return t;
    }

    private static FontFamily IconFont => (FontFamily)Application.Current.FindResource("F.Icon");

    private static StackPanel IconLabel(string glyph, string? label, double size = 15)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = size, VerticalAlignment = VerticalAlignment.Center });
        if (label is not null)
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(7, 0, 0, 1), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return panel;
    }

    private static Button BandButton(string glyph, string? label, string tip, Action click)
    {
        var b = new Button { Content = IconLabel(glyph, label), ToolTip = tip, Style = (Style)Application.Current.FindResource("BandButton") };
        AutomationName(b, label ?? tip);
        b.Click += (_, _) => click();
        return b;
    }

    private static void AutomationName(DependencyObject o, string name) => System.Windows.Automation.AutomationProperties.SetName(o, name);

    /// <summary>The coloured band: file badge and name, Save / Print / Open in app / More, Send back / Send to, and the ribbon tabs.</summary>
    private FrameworkElement Band()
    {
        var ext = Path.GetExtension(_host.FileName).TrimStart('.').ToUpperInvariant();
        var badge = new Border
        {
            Width = 28, Height = 34, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Center, Background = Brushes.White,
            Child = new TextBlock
            {
                Text = ext.Length is > 0 and <= 4 ? ext : "FILE", Foreground = _accent, FontSize = ext.Length > 3 ? 8 : 9.5, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 5),
            },
        };
        var titles = new StackPanel { Margin = new Thickness(11, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(new TextBlock { Text = _host.FileName, FontSize = 14.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis });
        titles.Children.Add(new TextBlock { Text = _host.Subtitle, FontSize = 12, Foreground = Brush("#D9FFFFFF"), TextTrimming = TextTrimming.CharacterEllipsis });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(_save);
        actions.Children.Add(_print);
        var app = DocTypes.AppName(_host.FileName);
        actions.Children.Add(BandButton("", app == "default app" ? "Open in app" : "Open in " + app,
            $"Open in {app}. When you save it there, LanChat offers to send the updated file.", () => OpenExternal(false)));
        Button? more = null;
        more = BandButton("", null, "More", () =>
        {
            var menu = new ContextMenu { PlacementTarget = more, Placement = PlacementMode.Bottom };
            menu.Items.Add(Mi("Open with…", "", () => OpenExternal(true)));
            menu.Items.Add(Mi("Download to Downloads\\LanChat", "", () =>
            {
                if (_host.SaveOriginal() is { } p) Status("Saved to " + Pretty(p), p);
            }));
            menu.Items.Add(Mi("Show in folder", "", () =>
            {
                if ((_savedPath is not null && File.Exists(_savedPath) ? _savedPath : _host.SaveOriginal()) is { } p) Shell.ShowInFolder(p);
            }));
            if (_printJob is not null)
            {
                menu.Items.Add(new Separator());
                menu.Items.Add(Mi("Print…", "", ShowPrint, "Ctrl+P"));
            }
            menu.IsOpen = true;
        });
        AutomationName(more, "More");
        actions.Children.Add(more);
        actions.Children.Add(_sendBack);
        actions.Children.Add(_sendTo);

        var top = new DockPanel { Margin = new Thickness(14, 7, 12, 3) };
        DockPanel.SetDock(badge, Dock.Left);
        DockPanel.SetDock(actions, Dock.Right);
        top.Children.Add(badge);
        top.Children.Add(actions);
        top.Children.Add(titles);

        var tabsRow = new DockPanel { Margin = new Thickness(10, 2, 10, 0) };
        _collapse = new Button
        {
            Style = (Style)Application.Current.FindResource("BandButton"), Padding = new Thickness(6, 2, 6, 2), VerticalAlignment = VerticalAlignment.Center,
            Content = new TextBlock { Text = "", FontFamily = IconFont, FontSize = 11 }, ToolTip = "Collapse the ribbon (Ctrl+F1)",
        };
        AutomationName(_collapse, "Collapse ribbon");
        _collapse.Click += (_, _) => ToggleRibbon();
        DockPanel.SetDock(_collapse, Dock.Right);
        tabsRow.Children.Add(_collapse);
        tabsRow.Children.Add(_tabHeaders);

        var stack = new StackPanel();
        stack.Children.Add(top);
        stack.Children.Add(tabsRow);
        return new Border { Background = _accent, Child = stack };
    }

    private Button? _collapse;

    private void Banner(string? text)
    {
        _bannerText.Text = text ?? "";
        _banner.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Status(string text, string? showPath = null)
    {
        _status.Inlines.Clear();
        _status.Inlines.Add(new Run(text));
        if (showPath is null) return;
        var link = new Hyperlink(new Run("Show in folder"));
        link.SetResourceReference(TextElement.ForegroundProperty, "B.Link");
        link.Click += (_, _) => Shell.ShowInFolder(showPath);
        _status.Inlines.Add(new Run("   "));
        _status.Inlines.Add(link);
    }

    private static string Pretty(string path)
    {
        var dl = KnownFolders.Downloads;
        return path.StartsWith(dl, StringComparison.OrdinalIgnoreCase) ? "Downloads" + path[dl.Length..] : path;
    }

    private void MarkDirty()
    {
        if (_dirty) return;
        _dirty = true;
        _save.IsEnabled = true;
        Title = "● " + _host.FileName + " — LanChat";
        UpdateSendButtons();
    }

    /// <summary>The viewer can save edits (Save button, "Send back").</summary>
    private void Editable(Func<string, Task> saver)
    {
        _saver = saver;
        _editable = true;
        _save.Visibility = Visibility.Visible;
        UpdateSendButtons();
    }

    private void Printable(Func<PrintJob> job)
    {
        _printJob = job;
        _print.Visibility = Visibility.Visible;
    }

    private bool HasEdits => _dirty || _savedPath is not null;

    /// <summary>
    /// "Send back to {chat}" (or "Send to {chat}" for my own file) sends the edited copy as a reply; it is enabled once
    /// there is an edited copy. "Send to…" picks other people or groups.
    /// </summary>
    private void UpdateSendButtons()
    {
        var verb = _host.IsMine ? "Send to " : "Send back to ";
        var target = _host.ChatTitle;
        var label = new TextBlock { Text = verb + target, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 1) };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = _host.IsMine ? "" : "", FontFamily = IconFont, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(label);
        _sendBack.Content = panel;
        AutomationName(_sendBack, verb + target);
        _sendBack.Visibility = _editable && _host.CanSendHere ? Visibility.Visible : Visibility.Collapsed;
        _sendBack.IsEnabled = HasEdits;
        // Disabled buttons show no tooltip unless asked to.
        ToolTipService.SetShowOnDisabled(_sendBack, true);
        _sendBack.ToolTip = HasEdits
            ? $"Save your changes and send “{EditedName()}” to {target} as a reply to the original"
            : $"Edit the file first: your edited copy is sent to {target} as a reply to the original";
        _sendTo.ToolTip = HasEdits
            ? "Send your edited copy to other people or groups"
            : "Forward this file to other people or groups";
    }

    private void Zoomable(Action<double> apply, double initial)
    {
        _zoomer = apply;
        Button Z(string glyph, string tip, Action a)
        {
            var b = new Button { Content = new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 13 }, ToolTip = tip, Style = (Style)Application.Current.FindResource("RibbonButton"), Padding = new Thickness(7, 3, 7, 3) };
            AutomationName(b, tip);
            b.Click += (_, _) => a();
            return b;
        }
        var label = new TextBlock { Width = 46, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        label.SetResourceReference(TextBlock.ForegroundProperty, "B.Muted");
        _statusRight.Children.Add(Z("", "Zoom out (Ctrl −)", () => Zoom(_zoom / 1.2)));
        _statusRight.Children.Add(label);
        _statusRight.Children.Add(Z("", "Zoom in (Ctrl +)", () => Zoom(_zoom * 1.2)));
        _statusRight.Margin = new Thickness(0, 0, 8, 0);
        _zoomLabel = label;
        Zoom(initial);
    }

    private TextBlock? _zoomLabel;

    private void Zoom(double z)
    {
        _zoom = Math.Clamp(z, 0.25, 4);
        if (_zoomLabel is not null) _zoomLabel.Text = $"{_zoom * 100:0}%";
        _zoomer?.Invoke(_zoom);
    }

    // ───────────────────────── actions ─────────────────────────

    private string EditedName() =>
        Path.GetFileNameWithoutExtension(_host.FileName) + " (edited)" + Path.GetExtension(_host.FileName);

    private async Task<bool> SaveAsync()
    {
        if (_saver is null) return false;
        try
        {
            Directory.CreateDirectory(_host.DownloadsDir);
            _savedPath ??= ChatNode.UniquePath(_host.DownloadsDir, EditedName());
            Mouse.OverrideCursor = Cursors.Wait;
            await _saver(_savedPath);
            _dirty = false;
            _save.IsEnabled = false;
            Title = _host.FileName + " — LanChat";
            Status("Saved to " + Pretty(_savedPath), _savedPath);
            UpdateSendButtons();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not save: " + ex.Message +
                (ex is IOException ? "\n\nIf the file is open in another app, close it there and try again." : ""), "LanChat");
            return false;
        }
        finally { Mouse.OverrideCursor = null; }
    }

    private async Task SendHere()
    {
        if (_dirty && !await SaveAsync()) return;
        if (_savedPath is null) return;
        try
        {
            _sendBack.IsEnabled = false;
            await _host.SendHereAsync(_savedPath);
            Status($"Sent “{Path.GetFileName(_savedPath)}” to {_host.ChatTitle}", _savedPath);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "LanChat"); }
        finally { UpdateSendButtons(); }
    }

    private async Task SendTo()
    {
        if (_dirty && !await SaveAsync()) return;
        try { await _host.SendToAsync(this, _savedPath); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "LanChat"); }
    }

    private async void OpenExternal(bool chooseApp)
    {
        string? path;
        if (HasEdits)
        {
            if (_dirty && !await SaveAsync()) return;
            path = _savedPath;
        }
        else path = _host.SaveOriginal();
        if (path is null) { MessageBox.Show(this, "The file could not be saved to the Downloads folder.", "LanChat"); return; }
        _host.OpenExternally(path, chooseApp);
        Status("Opened " + Pretty(path) + " — save it there and LanChat offers to send the update", path);
    }

    private void ShowPrint()
    {
        if (_printJob is null) return;
        try { PrintWindow.Show(this, _printJob()); }
        catch (Exception ex) { MessageBox.Show(this, "Printing is not available: " + ex.Message, "LanChat"); }
    }

    private async void OnKeys(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        if (ctrl && e.Key == Key.S && _saver is not null)
        {
            e.Handled = true;
            await SaveAsync();
        }
        else if (ctrl && e.Key == Key.P && _printJob is not null)
        {
            e.Handled = true;
            ShowPrint();
        }
        else if (ctrl && e.Key is Key.F or Key.H && _find is not null)
        {
            e.Handled = true;
            ShowFind(e.Key == Key.H);
        }
        else if (ctrl && e.Key == Key.F1)
        {
            e.Handled = true;
            ToggleRibbon();
        }
        else if (e.Key == Key.F3 && _find is not null)
        {
            e.Handled = true;
            FindNext(Keyboard.Modifiers == ModifierKeys.Shift);
        }
        else if (e.Key == Key.Escape)
        {
            if (_findBar is { Visibility: Visibility.Visible }) { e.Handled = true; HideFind(); return; }
            if (Keyboard.FocusedElement is TextBox { IsReadOnly: false } or DataGridCell or RichTextBox) return;
            e.Handled = true;
            Close();
        }
        else if (_zoomer is not null && ctrl && e.Key is Key.OemPlus or Key.Add or Key.OemMinus or Key.Subtract or Key.D0 or Key.NumPad0)
        {
            e.Handled = true;
            Zoom(e.Key is Key.D0 or Key.NumPad0 ? 1 : e.Key is Key.OemPlus or Key.Add ? _zoom * 1.2 : _zoom / 1.2);
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_dirty || _saver is null) return;
        e.Cancel = true;
        var answer = MessageBox.Show(this, $"Save your changes to “{EditedName()}” in Downloads\\LanChat?", "LanChat",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return;
        if (answer == MessageBoxResult.Yes && !await SaveAsync()) return;
        _dirty = false;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        foreach (var d in _owned) try { d.Dispose(); } catch { /* closing */ }
    }

    // ───────────────────────── loading ─────────────────────────

    private async Task LoadAsync()
    {
        try
        {
            switch (_kind)
            {
                case DocKind.Pdf: await ShowPdf(); break;
                case DocKind.Word: await Dispatcher.InvokeAsync(ShowWord, System.Windows.Threading.DispatcherPriority.Background); break;
                case DocKind.Sheet or DocKind.Csv: await ShowSheet(); break;
                case DocKind.Text: ShowText(); break;
                case DocKind.Image: ShowImage(); break;
                default: _body.Content = Centered("There is no built-in preview for this kind of file. Use “Open in app” above."); break;
            }
        }
        catch (Exception ex)
        {
            var msg = ex is DocException ? ex.Message : "This file could not be shown (" + ex.Message + ").";
            _body.Content = Centered(msg + "\n\nUse “Open in app” or “Open with…” above to view it with another program.");
            _saver = null;
            _editable = false;
            _save.Visibility = Visibility.Collapsed;
            _print.Visibility = Visibility.Collapsed;
            _printJob = null;
            ClearRibbon();
            UpdateSendButtons();
        }
    }

    private static T? FindChild<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is { } deeper) return deeper;
        }
        return null;
    }

    private static T? FindParent<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }
}
