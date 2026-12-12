using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanChat.Docs.Print;

namespace LanChat.App.Views;

/// <summary>
/// Office-style print page: printer, copies, pages, orientation, paper size, margins (and Excel options) on the left,
/// a live one-page preview on the right. Prints through the Windows print system (XPS), so any installed printer —
/// including "Microsoft Print to PDF" — works.
/// </summary>
public sealed class PrintWindow : Window
{
    private readonly PrintJob _job;
    private readonly ComboBox _printers = new();
    private readonly TextBox _copies = new() { Text = "1", Width = 52, TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Height = 30 };
    private readonly ComboBox _pagesMode = new();
    private readonly TextBox _range = new() { Height = 30, VerticalContentAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, ToolTip = "For example 1-3, 5" };
    private readonly ComboBox _orientation = new();
    private readonly ComboBox _paper = new();
    private readonly ComboBox _margins = new();
    private readonly CheckBox _fit = new() { Content = "Fit all columns on one page width" };
    private readonly CheckBox _grid = new() { Content = "Print gridlines" };
    private readonly CheckBox _allSheets = new() { Content = "Print the entire workbook" };
    private readonly Image _preview = new() { Stretch = Stretch.Uniform };
    private readonly Border _page;
    private readonly TextBlock _pageInfo = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 10, 0), FontSize = 13 };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontSize = 12.5 };
    private readonly Button _print;
    private DocumentPaginator? _paginator;
    private int _pageIndex;
    private bool _ready;

    private sealed record Paper(string Name, Size Size, PageMediaSize? Media)
    {
        public override string ToString() => Name;
    }

    private sealed record Printer(string Name, string Detail, PrintQueue? Queue)
    {
        public override string ToString() => Name;
    }

    private PrintWindow(Window owner, PrintJob job)
    {
        _job = job;
        Owner = owner;
        Title = "Print — " + job.Title;
        Style = (Style)Application.Current.FindResource("WindowBase");
        var wa = SystemParameters.WorkArea;
        Width = Math.Min(980, wa.Width - 40);
        Height = Math.Min(680, wa.Height - 20);
        MinWidth = 640;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "B.Canvas");

        _print = new Button
        {
            Style = (Style)Application.Current.FindResource("PrimaryButton"), Padding = new Thickness(26, 9, 26, 9), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Left,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children =
                {
                    new TextBlock { Text = "", FontFamily = (FontFamily)Application.Current.FindResource("F.Icon"), FontSize = 16, VerticalAlignment = VerticalAlignment.Center },
                    new TextBlock { Text = "Print", Margin = new Thickness(8, 0, 0, 1), FontSize = 14.5, VerticalAlignment = VerticalAlignment.Center },
                },
            },
        };
        System.Windows.Automation.AutomationProperties.SetName(_print, "Print");
        _print.Click += (_, _) => DoPrint();

        // Left: settings.
        var left = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        var title = new TextBlock { Text = "Print", FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) };
        title.SetResourceReference(TextBlock.ForegroundProperty, "B.Title");
        left.Children.Add(title);
        var copiesRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        copiesRow.Children.Add(_print);
        var copiesLabel = Label("Copies");
        copiesLabel.Margin = new Thickness(18, 0, 8, 0);
        copiesLabel.VerticalAlignment = VerticalAlignment.Center;
        copiesRow.Children.Add(copiesLabel);
        copiesRow.Children.Add(_copies);
        System.Windows.Automation.AutomationProperties.SetName(_copies, "Copies");
        left.Children.Add(copiesRow);

        left.Children.Add(Section("Printer"));
        left.Children.Add(_printers);
        left.Children.Add(Section("Settings"));
        _pagesMode.Items.Add("Print all pages");
        _pagesMode.Items.Add("Print current page");
        _pagesMode.Items.Add("Custom range");
        _pagesMode.SelectedIndex = 0;
        left.Children.Add(_pagesMode);
        left.Children.Add(Spaced(_range));
        _orientation.Items.Add("Portrait orientation");
        _orientation.Items.Add("Landscape orientation");
        left.Children.Add(Spaced(_orientation));
        left.Children.Add(Spaced(_paper));
        foreach (var (name, _) in PrintSettings.MarginPresets) _margins.Items.Add(name + " margins");
        left.Children.Add(Spaced(_margins));
        if (job.IsSheet)
        {
            left.Children.Add(Spaced(_fit));
            left.Children.Add(Spaced(_grid));
            if (job.HasManySheets) left.Children.Add(Spaced(_allSheets));
        }
        _error.SetResourceReference(TextBlock.ForegroundProperty, "B.Danger");
        left.Children.Add(_error);
        foreach (var c in new Control[] { _printers, _pagesMode, _orientation, _paper, _margins })
        {
            c.Height = 32;
            System.Windows.Automation.AutomationProperties.SetName(c, c == _printers ? "Printer" : c == _pagesMode ? "Pages" : c == _orientation ? "Orientation" : c == _paper ? "Paper size" : "Margins");
        }
        System.Windows.Automation.AutomationProperties.SetName(_range, "Page range");
        foreach (var c in new[] { _fit, _grid, _allSheets }) c.SetResourceReference(ForegroundProperty, "B.Text");

        var leftScroll = new ScrollViewer { Content = left, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Width = 330, Focusable = false };
        var leftBorder = new Border { Child = leftScroll, BorderThickness = new Thickness(0, 0, 1, 0) };
        leftBorder.SetResourceReference(Border.BackgroundProperty, "B.Surface");
        leftBorder.SetResourceReference(Border.BorderBrushProperty, "B.Divider");

        // Right: preview.
        _page = new Border
        {
            Background = Brushes.White, Child = _preview, Margin = new Thickness(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.22 },
        };
        System.Windows.Automation.AutomationProperties.SetName(_preview, "Print preview");
        var prev = NavButton("", "Previous page", () => ShowPage(_pageIndex - 1));
        var next = NavButton("", "Next page", () => ShowPage(_pageIndex + 1));
        _pageInfo.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
        var nav = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 10) };
        nav.Children.Add(prev);
        nav.Children.Add(_pageInfo);
        nav.Children.Add(next);
        var right = new DockPanel();
        DockPanel.SetDock(nav, Dock.Bottom);
        right.Children.Add(nav);
        right.Children.Add(_page);

        var root = new DockPanel();
        DockPanel.SetDock(leftBorder, Dock.Left);
        root.Children.Add(leftBorder);
        root.Children.Add(right);
        Content = root;

        FillPrinters();
        ApplyDefaults();
        foreach (var c in new Selector[] { _printers, _pagesMode, _orientation, _paper, _margins })
            c.SelectionChanged += (_, _) => Changed(c);
        foreach (var c in new[] { _fit, _grid, _allSheets })
        {
            c.Checked += (_, _) => Rebuild();
            c.Unchecked += (_, _) => Rebuild();
        }
        _range.LostFocus += (_, _) => UpdateInfo();
        _range.KeyDown += (_, e) => { if (e.Key == Key.Enter) UpdateInfo(); };
        right.SizeChanged += (_, _) => ShowPage(_pageIndex);
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
            else if (e.Key is Key.PageDown or Key.Right && Keyboard.FocusedElement is not TextBox) { ShowPage(_pageIndex + 1); e.Handled = true; }
            else if (e.Key is Key.PageUp or Key.Left && Keyboard.FocusedElement is not TextBox) { ShowPage(_pageIndex - 1); e.Handled = true; }
        };
        _ready = true;
        Loaded += (_, _) => Rebuild();
    }

    public static void Show(Window owner, PrintJob job) => new PrintWindow(owner, job).ShowDialog();

    private static TextBlock Label(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 13 };
        t.SetResourceReference(TextBlock.ForegroundProperty, "B.Text2");
        return t;
    }

    private static TextBlock Section(string text)
    {
        var t = new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 6) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
        return t;
    }

    private static T Spaced<T>(T e) where T : FrameworkElement
    {
        e.Margin = new Thickness(0, 8, 0, 0);
        return e;
    }

    private static Button NavButton(string glyph, string tip, Action click)
    {
        var b = new Button
        {
            Content = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.FindResource("F.Icon"), FontSize = 13 },
            Style = (Style)Application.Current.FindResource("RibbonButton"), Padding = new Thickness(10, 6, 10, 6), ToolTip = tip,
        };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => click();
        return b;
    }

    private void FillPrinters()
    {
        try
        {
            using var server = new LocalPrintServer();
            var defaultName = LocalPrintServer.GetDefaultPrintQueue()?.FullName;
            var queues = server.GetPrintQueues([EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections])
                .OrderBy(q => q.FullName, StringComparer.CurrentCultureIgnoreCase).ToList();
            foreach (var q in queues)
            {
                var detail = q.IsOffline ? "Offline" : q.IsInError ? "Error" : q.NumberOfJobs > 0 ? $"{q.NumberOfJobs} document(s) waiting" : "Ready";
                _printers.Items.Add(new Printer(q.FullName, detail, q));
            }
            _printers.SelectedItem = _printers.Items.OfType<Printer>().FirstOrDefault(p => p.Name == defaultName) ?? _printers.Items.OfType<Printer>().FirstOrDefault();
        }
        catch (Exception ex)
        {
            _error.Text = "Printers could not be listed: " + ex.Message;
        }
        if (_printers.Items.Count == 0)
        {
            _printers.Items.Add(new Printer("No printer installed", "", null));
            _printers.SelectedIndex = 0;
            _print.IsEnabled = false;
        }
        FillPapers();
    }

    private void FillPapers()
    {
        var previous = (_paper.SelectedItem as Paper)?.Name;
        _paper.Items.Clear();
        var queue = (_printers.SelectedItem as Printer)?.Queue;
        try
        {
            if (queue?.GetPrintCapabilities()?.PageMediaSizeCapability is { Count: > 0 } sizes)
                foreach (var m in sizes)
                {
                    if (m.Width is not { } w || m.Height is not { } h || w < 100 || h < 100) continue;
                    var name = m.PageMediaSizeName is { } n && n != PageMediaSizeName.Unknown ? Pretty(n.ToString()) : $"{w / 96:0.#}\" × {h / 96:0.#}\"";
                    if (_paper.Items.OfType<Paper>().Any(p => p.Name == name)) continue;
                    _paper.Items.Add(new Paper($"{name}  ({w / 96 * 2.54:0.#} × {h / 96 * 2.54:0.#} cm)", new Size(w, h), m));
                }
        }
        catch { /* driver without capabilities: common sizes below */ }
        if (_paper.Items.Count == 0)
        {
            _paper.Items.Add(new Paper("Letter  (21.6 × 27.9 cm)", PrintSettings.Letter, null));
            _paper.Items.Add(new Paper("A4  (21 × 29.7 cm)", PrintSettings.A4, null));
            _paper.Items.Add(new Paper("Legal  (21.6 × 35.6 cm)", new Size(816, 1344), null));
        }
        var want = _job.Defaults.Paper;
        _paper.SelectedItem = _paper.Items.OfType<Paper>().FirstOrDefault(p => p.Name == previous)
                              ?? _paper.Items.OfType<Paper>().FirstOrDefault(p => Math.Abs(p.Size.Width - want.Width) < 4 && Math.Abs(p.Size.Height - want.Height) < 4)
                              ?? _paper.Items.OfType<Paper>().FirstOrDefault(p => p.Name.StartsWith(System.Globalization.RegionInfo.CurrentRegion.IsMetric ? "ISO A4" : "North America Letter", StringComparison.Ordinal))
                              ?? _paper.Items[0];
    }

    /// <summary>"ISOA4" → "ISO A4", "NorthAmericaLetter" → "North America Letter".</summary>
    private static string Pretty(string name)
    {
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && (char.IsLower(name[i - 1]) || i + 1 < name.Length && char.IsLower(name[i + 1]) && char.IsUpper(name[i - 1]))) sb.Append(' ');
            sb.Append(name[i]);
        }
        return sb.ToString().Replace("ISOA", "ISO A").Replace("ISOB", "ISO B");
    }

    private void ApplyDefaults()
    {
        var d = _job.Defaults;
        _orientation.SelectedIndex = d.Landscape ? 1 : 0;
        var i = 0;
        foreach (var (_, m) in PrintSettings.MarginPresets)
        {
            if (Math.Abs(m.Left - d.Margin.Left) < 1 && Math.Abs(m.Top - d.Margin.Top) < 1 && Math.Abs(m.Right - d.Margin.Right) < 1) { _margins.SelectedIndex = i; break; }
            i++;
        }
        if (_margins.SelectedIndex < 0)
        {
            _margins.Items.Insert(0, $"Document margins");
            _margins.SelectedIndex = 0;
        }
        _fit.IsChecked = d.FitWidth;
        _grid.IsChecked = d.Gridlines;
    }

    private void Changed(Selector c)
    {
        if (!_ready) return;
        if (c == _printers) { FillPapers(); return; }
        if (c == _pagesMode)
        {
            _range.Visibility = _pagesMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            if (_pagesMode.SelectedIndex == 2) _range.Focus();
            UpdateInfo();
            return;
        }
        Rebuild();
    }

    private PrintSettings Settings()
    {
        var d = _job.Defaults;
        var margin = d.Margin;
        var mi = _margins.SelectedIndex - (_margins.Items.Count > PrintSettings.MarginPresets.Count ? 1 : 0);
        if (mi >= 0 && mi < PrintSettings.MarginPresets.Count) margin = PrintSettings.MarginPresets[mi].Margin;
        return d with
        {
            Paper = (_paper.SelectedItem as Paper)?.Size ?? d.Paper,
            Landscape = _orientation.SelectedIndex == 1,
            Margin = margin,
            FitWidth = _fit.IsChecked == true,
            Gridlines = _grid.IsChecked == true,
            AllSheets = _allSheets.IsChecked == true,
        };
    }

    private void Rebuild()
    {
        if (!_ready || !IsLoaded) return;
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            _paginator = _job.CreatePaginator(Settings());
            if (!_paginator.IsPageCountValid) _paginator.ComputePageCount();
            _error.Text = "";
            ShowPage(Math.Min(_pageIndex, Math.Max(0, _paginator.PageCount - 1)));
        }
        catch (Exception ex)
        {
            _paginator = null;
            _preview.Source = null;
            _error.Text = "The preview could not be made: " + ex.Message;
        }
        finally { Mouse.OverrideCursor = null; }
    }

    private void ShowPage(int index)
    {
        if (_paginator is null || _paginator.PageCount == 0) return;
        _pageIndex = Math.Clamp(index, 0, _paginator.PageCount - 1);
        try
        {
            var page = _paginator.GetPage(_pageIndex);
            var size = page.Size.Width > 0 ? page.Size : _paginator.PageSize;
            var host = (FrameworkElement)_page.Parent;
            var room = new Size(Math.Max(100, host.ActualWidth - 60), Math.Max(100, host.ActualHeight - 100));
            var scale = Math.Min(room.Width / size.Width, room.Height / size.Height);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var px = scale * dpi;
            var bmp = new RenderTargetBitmap(Math.Max(1, (int)(size.Width * px)), Math.Max(1, (int)(size.Height * px)), 96 * px, 96 * px, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen()) dc.DrawRectangle(Brushes.White, null, new Rect(size));
            bmp.Render(dv);
            bmp.Render(page.Visual);
            bmp.Freeze();
            _preview.Source = bmp;
            _preview.Width = size.Width * scale;
            _preview.Height = size.Height * scale;
        }
        catch (Exception ex) { _error.Text = "The preview could not be drawn: " + ex.Message; }
        UpdateInfo();
    }

    private List<int>? Pages()
    {
        if (_paginator is null) return null;
        return _pagesMode.SelectedIndex switch
        {
            1 => [_pageIndex],
            2 => PrintJob.ParseRange(_range.Text, _paginator.PageCount),
            _ => PrintJob.ParseRange(null, _paginator.PageCount),
        };
    }

    private void UpdateInfo()
    {
        if (_paginator is null) { _pageInfo.Text = ""; return; }
        _pageInfo.Text = $"{_pageIndex + 1} of {_paginator.PageCount}";
        var pages = Pages();
        if (pages is null) _error.Text = $"Type pages like 1-3, 5 (1 to {_paginator.PageCount}).";
        else if (_error.Text.StartsWith("Type pages", StringComparison.Ordinal)) _error.Text = "";
        _print.IsEnabled = pages is { Count: > 0 } && (_printers.SelectedItem as Printer)?.Queue is not null;
    }

    private void DoPrint()
    {
        if (_paginator is null || (_printers.SelectedItem as Printer)?.Queue is not { } queue || Pages() is not { Count: > 0 } pages) return;
        if (!int.TryParse(_copies.Text, out var copies) || copies is < 1 or > 999) { _error.Text = "Copies must be a number from 1 to 999."; return; }
        try
        {
            Mouse.OverrideCursor = Cursors.Wait;
            var settings = Settings();
            var ticket = (queue.UserPrintTicket ?? queue.DefaultPrintTicket)?.Clone() ?? new PrintTicket();
            ticket.PageOrientation = settings.Landscape ? PageOrientation.Landscape : PageOrientation.Portrait;
            ticket.PageMediaSize = (_paper.SelectedItem as Paper)?.Media ?? new PageMediaSize(settings.Paper.Width, settings.Paper.Height);
            ticket.CopyCount = copies;
            try
            {
                var result = queue.MergeAndValidatePrintTicket(queue.UserPrintTicket ?? queue.DefaultPrintTicket, ticket);
                ticket = result.ValidatedPrintTicket;
            }
            catch { /* use the ticket as built */ }
            // A fresh paginator: the preview one has handed out visuals already.
            var paginator = _job.CreatePaginator(settings);
            if (!paginator.IsPageCountValid) paginator.ComputePageCount();
            var writer = PrintQueue.CreateXpsDocumentWriter(queue);
            writer.Write(new PageRangePaginator(paginator, pages), ticket);
            if (Owner is DocumentWindow) { }
            Close();
        }
        catch (PrintingCanceledException) { /* the user cancelled the driver's dialog (e.g. Print to PDF's Save As) */ }
        catch (Exception ex) { _error.Text = "Printing failed: " + ex.Message; }
        finally { Mouse.OverrideCursor = null; }
    }
}
