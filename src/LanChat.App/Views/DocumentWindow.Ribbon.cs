using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace LanChat.App.Views;

/// <summary>Ribbon building blocks: tabs, labelled groups, big/small/toggle/drop-down buttons, colour pickers, find bar.</summary>
public sealed partial class DocumentWindow
{
    private readonly StackPanel _tabHeaders = new() { Orientation = Orientation.Horizontal };
    private readonly Border _ribbonPanel = CreateRibbonPanel();
    private readonly List<(RadioButton Header, FrameworkElement Content)> _tabs = [];
    private bool _ribbonCollapsed;

    private static Border CreateRibbonPanel()
    {
        var b = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Visibility = Visibility.Collapsed, MinHeight = 0 };
        b.SetResourceReference(Border.BackgroundProperty, "B.Surface");
        b.SetResourceReference(Border.BorderBrushProperty, "B.Divider");
        return b;
    }

    private void ClearRibbon()
    {
        _tabs.Clear();
        _tabHeaders.Children.Clear();
        _ribbonPanel.Child = null;
        _ribbonPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>Adds a ribbon tab and returns the panel its groups go in. The first tab is selected.</summary>
    private Panel AddTab(string name)
    {
        var groups = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 4, 6, 0) };
        var scroller = RibbonScroller(groups);
        var header = new RadioButton
        {
            Content = name, GroupName = "ribbon-" + GetHashCode(), Style = (Style)Application.Current.FindResource("RibbonTab"), Tag = _accent,
        };
        AutomationName(header, name + " tab");
        header.Checked += (_, _) => { _ribbonPanel.Child = scroller; if (_ribbonCollapsed) ToggleRibbon(); };
        header.PreviewMouseLeftButtonDown += (_, e) =>
        {
            // Clicking the selected tab again collapses / restores the ribbon (as in Office).
            if (header.IsChecked == true) { ToggleRibbon(); e.Handled = true; }
        };
        _tabHeaders.Children.Add(header);
        _tabs.Add((header, scroller));
        if (_tabs.Count == 1)
        {
            header.IsChecked = true;
            _ribbonPanel.Child = scroller;
            _ribbonPanel.Visibility = Visibility.Visible;
        }
        return groups;
    }

    /// <summary>
    /// A tab's groups in a strip that scrolls sideways when the window is too narrow for them: the mouse wheel or the
    /// arrow buttons at the edges (shown only while there is more to see) move it, as in Office's narrow ribbon.
    /// </summary>
    private static FrameworkElement RibbonScroller(Panel groups)
    {
        var scroller = new ScrollViewer
        {
            Content = groups, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        };
        var host = new Grid { Height = 96 };
        host.Children.Add(scroller);
        RepeatButton Arrow(string glyph, HorizontalAlignment side, double step)
        {
            var b = new RepeatButton
            {
                Content = new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 10 }, Width = 22, HorizontalAlignment = side,
                Margin = new Thickness(0, 4, 0, 4), Focusable = false, Interval = 60, Delay = 250, Visibility = Visibility.Collapsed,
                Cursor = Cursors.Hand, ToolTip = step < 0 ? "Scroll the ribbon left" : "Scroll the ribbon right",
                Style = (Style)Application.Current.FindResource("RibbonButton"),
            };
            b.SetResourceReference(Control.BackgroundProperty, "B.Surface");
            b.Click += (_, _) => scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset + step);
            host.Children.Add(b);
            return b;
        }
        var left = Arrow("\uE76B", HorizontalAlignment.Left, -60);
        var right = Arrow("\uE76C", HorizontalAlignment.Right, 60);
        void Update()
        {
            left.Visibility = scroller.HorizontalOffset > 0.5 ? Visibility.Visible : Visibility.Collapsed;
            right.Visibility = scroller.HorizontalOffset < scroller.ScrollableWidth - 0.5 ? Visibility.Visible : Visibility.Collapsed;
        }
        scroller.ScrollChanged += (_, _) => Update();
        scroller.PreviewMouseWheel += (_, e) =>
        {
            if (scroller.ScrollableWidth <= 0) return;
            scroller.ScrollToHorizontalOffset(scroller.HorizontalOffset - e.Delta / 2.0);
            e.Handled = true;
        };
        return host;
    }

    private void ToggleRibbon()
    {
        if (_tabs.Count == 0) return;
        _ribbonCollapsed = !_ribbonCollapsed;
        _ribbonPanel.Visibility = _ribbonCollapsed ? Visibility.Collapsed : Visibility.Visible;
        if (_collapse?.Content is TextBlock t) t.Text = _ribbonCollapsed ? "" : "";
        if (_collapse is not null) _collapse.ToolTip = _ribbonCollapsed ? "Show the ribbon (Ctrl+F1)" : "Collapse the ribbon (Ctrl+F1)";
    }

    /// <summary>A labelled group on a tab; returns the horizontal panel for its controls.</summary>
    private Panel AddGroup(Panel tab, string label)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Height = 72 };
        var caption = new TextBlock { Text = label, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 3) };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "B.Muted");
        var dock = new DockPanel { Margin = new Thickness(4, 0, 6, 0) };
        DockPanel.SetDock(caption, Dock.Bottom);
        dock.Children.Add(caption);
        dock.Children.Add(content);
        var group = new Border { BorderThickness = new Thickness(0, 0, 1, 0), Margin = new Thickness(0, 0, 4, 2), Child = dock };
        group.SetResourceReference(Border.BorderBrushProperty, "B.Divider");
        tab.Children.Add(group);
        return content;
    }

    private static TextBlock Glyph(string glyph, double size) => new()
    {
        Text = glyph, FontFamily = IconFont, FontSize = size, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>Text "icons" for B / I / U / S / x² etc.</summary>
    private static TextBlock Letter(string text, Action<TextBlock>? style = null)
    {
        var t = new TextBlock { Text = text, FontSize = 14, FontFamily = new FontFamily("Segoe UI"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        style?.Invoke(t);
        return t;
    }

    private static T Prep<T>(T b, string tip, string name) where T : ButtonBase
    {
        b.ToolTip = tip;
        b.Focusable = false; // keep the caret / selection in the document
        AutomationName(b, name);
        return b;
    }

    /// <summary>Large button: icon above a label.</summary>
    private static Button Big(string glyph, string label, string tip, Action click)
    {
        var panel = new StackPanel { Width = Math.Max(46, label.Length * 6.2 + 8) };
        panel.Children.Add(Glyph(glyph, 22));
        panel.Children.Add(new TextBlock { Text = label, FontSize = 12, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), MaxWidth = 76 });
        var b = Prep(new Button { Content = panel, Style = (Style)Application.Current.FindResource("RibbonButton"), Padding = new Thickness(4, 5, 4, 3), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch }, tip, label);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Small button: icon and optional label in a row.</summary>
    private static Button Small(object icon, string? label, string tip, Action click)
    {
        var b = Prep(new Button { Content = SmallContent(icon, label), Style = (Style)Application.Current.FindResource("RibbonButton"), Height = 24 }, tip, label ?? tip);
        b.Click += (_, _) => click();
        return b;
    }

    private static object SmallContent(object icon, string? label)
    {
        var ic = icon as UIElement ?? Glyph((string)icon, 15);
        if (label is null) { if (ic is FrameworkElement fe) fe.MinWidth = 16; return ic; }
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(ic);
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(6, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    /// <summary>On/off button (bold, wrap text, …). <paramref name="click"/> gets the new state.</summary>
    private static ToggleButton Toggle(object icon, string? label, string tip, Action<bool> click)
    {
        var b = Prep(new ToggleButton { Content = SmallContent(icon, label), Style = (Style)Application.Current.FindResource("RibbonToggle"), Height = 24, MinWidth = 26 }, tip, label ?? tip);
        b.Click += (_, _) => click(b.IsChecked == true);
        return b;
    }

    /// <summary>Button that opens a menu below it (small, or big with <paramref name="big"/>).</summary>
    private static Button DropButton(object icon, string? label, string tip, Func<IEnumerable<object>> items, bool big = false)
    {
        UIElement content;
        if (big)
        {
            var panel = new StackPanel { Width = Math.Max(46, (label?.Length ?? 3) * 6.2 + 8) };
            panel.Children.Add(icon as UIElement ?? Glyph((string)icon, 22));
            var text = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
            text.Children.Add(new TextBlock { Text = label, FontSize = 12 });
            text.Children.Add(new TextBlock { Text = "", FontFamily = IconFont, FontSize = 8, Margin = new Thickness(3, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(text);
            content = panel;
        }
        else
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add((UIElement)SmallContent(icon, label));
            row.Children.Add(new TextBlock { Text = "", FontFamily = IconFont, FontSize = 8, Margin = new Thickness(4, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            content = row;
        }
        var b = Prep(new Button
        {
            Content = content, Style = (Style)Application.Current.FindResource("RibbonButton"),
            Padding = big ? new Thickness(4, 5, 4, 3) : new Thickness(5, 2, 5, 2), Height = big ? double.NaN : 24,
            HorizontalContentAlignment = big ? HorizontalAlignment.Center : HorizontalAlignment.Left,
        }, tip, label ?? tip);
        b.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = b, Placement = PlacementMode.Bottom };
            foreach (var i in items()) menu.Items.Add(i);
            menu.IsOpen = true;
        };
        return b;
    }

    /// <summary>Controls stacked in a column (two or three small buttons).</summary>
    private static StackPanel Col(params UIElement[] items)
    {
        var p = new StackPanel { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(1, 0, 1, 0) };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    private static StackPanel Row(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    /// <summary>Menu item with an icon (glyph) and optional shortcut text.</summary>
    private static MenuItem Mi(string header, string? glyph, Action click, string? gesture = null, bool enabled = true, bool isChecked = false)
    {
        var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "", IsEnabled = enabled, IsChecked = isChecked };
        if (glyph is not null && !isChecked) mi.Icon = new TextBlock { Text = glyph, Style = (Style)Application.Current.FindResource("MenuGlyph") };
        AutomationName(mi, header);
        mi.Click += (_, _) => click();
        return mi;
    }

    private static MenuItem Sub(string header, string? glyph, params object[] items)
    {
        var mi = new MenuItem { Header = header };
        if (glyph is not null) mi.Icon = new TextBlock { Text = glyph, Style = (Style)Application.Current.FindResource("MenuGlyph") };
        foreach (var i in items) mi.Items.Add(i);
        return mi;
    }

    private static ComboBox Combo(double width, string tip, IEnumerable<string> items, bool editable = true)
    {
        var c = new ComboBox { Width = width, IsEditable = editable, Style = (Style)Application.Current.FindResource("RibbonCombo"), ToolTip = tip };
        foreach (var i in items) c.Items.Add(i);
        AutomationName(c, tip);
        return c;
    }

    // ───────────────────────── colours ─────────────────────────

    private static readonly string[] ThemeColors = ["FFFFFF", "000000", "E7E6E6", "44546A", "4472C4", "ED7D31", "A5A5A5", "FFC000", "5B9BD5", "70AD47"];
    private static readonly string[] StandardColors = ["C00000", "FF0000", "FFC000", "FFFF00", "92D050", "00B050", "00B0F0", "0070C0", "002060", "7030A0"];
    private static readonly string[] HighlightColors = ["FFFF00", "00FF00", "00FFFF", "FF00FF", "0000FF", "FF0000", "000080", "008080", "008000", "800080", "800000", "808000", "808080", "C0C0C0", "000000"];

    private static string Lighten(string hex, double amount)
    {
        var c = (Color)ColorConverter.ConvertFromString("#" + hex);
        byte L(byte v) => (byte)Math.Round(v + (255 - v) * amount);
        return $"{L(c.R):X2}{L(c.G):X2}{L(c.B):X2}";
    }

    private static string Darken(string hex, double amount)
    {
        var c = (Color)ColorConverter.ConvertFromString("#" + hex);
        byte D(byte v) => (byte)Math.Round(v * (1 - amount));
        return $"{D(c.R):X2}{D(c.G):X2}{D(c.B):X2}";
    }

    /// <summary>
    /// Split colour button: the left part applies the last colour, the arrow opens a palette.
    /// <paramref name="apply"/> gets "RRGGBB", or "" for automatic / no colour.
    /// </summary>
    private static FrameworkElement ColorPicker(UIElement icon, string tip, string initial, Action<string> apply, string noneLabel, bool highlight = false)
    {
        var current = initial;
        var bar = new Border { Height = 4, Width = 18, Margin = new Thickness(0, 1, 0, 0), Background = Brush("#" + initial) };
        var face = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        face.Children.Add(icon);
        face.Children.Add(bar);
        var main = Prep(new Button { Content = face, Style = (Style)Application.Current.FindResource("RibbonButton"), Height = 24, Padding = new Thickness(4, 1, 2, 1) }, tip, tip);
        main.Click += (_, _) => apply(current);
        var arrow = Prep(new Button
        {
            Content = new TextBlock { Text = "", FontFamily = IconFont, FontSize = 8 }, Style = (Style)Application.Current.FindResource("RibbonButton"),
            Height = 24, Padding = new Thickness(2, 1, 3, 1),
        }, tip + " — choose colour", tip + " colours");
        arrow.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = main, Placement = PlacementMode.Bottom };
            void Pick(string hex)
            {
                menu.IsOpen = false;
                if (hex.Length > 0) { current = hex; bar.Background = Brush("#" + hex); }
                apply(hex);
            }
            menu.Items.Add(Mi(noneLabel, "", () => Pick("")));
            var grid = new StackPanel { Margin = new Thickness(6, 4, 6, 4) };
            void Swatches(IEnumerable<string> colors, string caption)
            {
                var cap = new TextBlock { Text = caption, FontSize = 11, Margin = new Thickness(2, 4, 0, 4) };
                cap.SetResourceReference(TextBlock.ForegroundProperty, "B.Muted");
                grid.Children.Add(cap);
                var wrap = new WrapPanel { Width = highlight ? 5 * 24 : 10 * 22 };
                foreach (var hex in colors)
                {
                    var sw = new Button
                    {
                        Width = highlight ? 22 : 18, Height = highlight ? 22 : 18, Margin = new Thickness(2), Background = Brush("#" + hex), BorderBrush = Brush("#9AA5AB"),
                        BorderThickness = new Thickness(1), Cursor = Cursors.Hand, ToolTip = "#" + hex, Focusable = false,
                        Template = SwatchTemplate,
                    };
                    AutomationName(sw, "Colour #" + hex);
                    var h = hex;
                    sw.Click += (_, _) => Pick(h);
                    wrap.Children.Add(sw);
                }
                grid.Children.Add(wrap);
            }
            if (highlight) Swatches(HighlightColors, "Highlight colours");
            else
            {
                Swatches(ThemeColors, "Theme colours");
                Swatches(ThemeColors.Select(c => c is "FFFFFF" ? "F2F2F2" : c is "000000" ? "7F7F7F" : Lighten(c, 0.6)), "Lighter");
                Swatches(ThemeColors.Select(c => c is "FFFFFF" ? "BFBFBF" : c is "000000" ? "262626" : Darken(c, 0.25)), "Darker");
                Swatches(StandardColors, "Standard colours");
            }
            menu.Items.Add(new MenuItem { Header = grid, StaysOpenOnClick = true, Style = (Style)Application.Current.FindResource("PlainMenuItem") });
            menu.IsOpen = true;
        };
        return Row(main, arrow);
    }

    private static readonly ControlTemplate SwatchTemplate = CreateSwatchTemplate();

    private static ControlTemplate CreateSwatchTemplate()
    {
        var t = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(BorderThicknessProperty));
        t.VisualTree = bd;
        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(BorderBrushProperty, Brushes.Black));
        hover.Setters.Add(new Setter(BorderThicknessProperty, new Thickness(2)));
        t.Triggers.Add(hover);
        return t;
    }

    // ───────────────────────── find & replace bar ─────────────────────────

    /// <summary>Search callbacks of the current viewer: find(text, matchCase, backwards) → found.</summary>
    private Func<string, bool, bool, bool>? _find;
    /// <summary>Replace the current match: (find, replacement, matchCase) → replaced.</summary>
    private Func<string, string, bool, bool>? _replaceOne;
    /// <summary>Replace everywhere: (find, replacement, matchCase) → count.</summary>
    private Func<string, string, bool, int>? _replaceAll;
    private Border? _findBar;
    private TextBox? _findBox, _replaceBox;
    private CheckBox? _matchCase;
    private FrameworkElement? _replacePart;
    private TextBlock? _findInfo;

    private void Searchable(Func<string, bool, bool, bool> find, Func<string, string, bool, bool>? replaceOne = null, Func<string, string, bool, int>? replaceAll = null)
    {
        _find = find;
        _replaceOne = replaceOne;
        _replaceAll = replaceAll;
    }

    private void ShowFind(bool replace)
    {
        if (_find is null) return;
        if (_findBar is null) BuildFindBar();
        _findBar!.Visibility = Visibility.Visible;
        _replacePart!.Visibility = replace && _replaceOne is not null ? Visibility.Visible : Visibility.Collapsed;
        _findBox!.Focus();
        _findBox.SelectAll();
    }

    private void HideFind()
    {
        if (_findBar is not null) _findBar.Visibility = Visibility.Collapsed;
    }

    private bool FindNext(bool backwards = false)
    {
        if (_find is null || _findBox is null || _findBox.Text.Length == 0) { ShowFind(false); return false; }
        var found = _find(_findBox.Text, _matchCase?.IsChecked == true, backwards);
        if (_findInfo is not null) _findInfo.Text = found ? "" : "No matches";
        return found;
    }

    private void BuildFindBar()
    {
        TextBox Box(string tip)
        {
            var b = new TextBox { Width = 200, Margin = new Thickness(4, 0, 4, 0), Padding = new Thickness(4, 3, 4, 3), VerticalContentAlignment = VerticalAlignment.Center, ToolTip = tip };
            AutomationName(b, tip);
            return b;
        }
        Button B(string content, string tip, Action a, bool glyph = false)
        {
            var b = new Button
            {
                Content = glyph ? Glyph(content, 13) : new TextBlock { Text = content }, ToolTip = tip, Style = (Style)Application.Current.FindResource("RibbonButton"),
                Padding = new Thickness(8, 3, 8, 3), VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationName(b, tip);
            b.Click += (_, _) => a();
            return b;
        }
        TextBlock L(string t)
        {
            var l = new TextBlock { Text = t, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            l.SetResourceReference(TextBlock.ForegroundProperty, "B.Text2");
            return l;
        }
        _findBox = Box("Find");
        _findBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            FindNext(Keyboard.Modifiers == ModifierKeys.Shift);
        };
        _replaceBox = Box("Replace with");
        _matchCase = new CheckBox { Content = "Match case", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) };
        _matchCase.SetResourceReference(ForegroundProperty, "B.Text2");
        _findInfo = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        _findInfo.SetResourceReference(TextBlock.ForegroundProperty, "B.Danger");
        var replace = Row(L("Replace"), _replaceBox,
            B("Replace", "Replace this match and find the next", () =>
            {
                if (_replaceOne is null || _findBox.Text.Length == 0) return;
                _replaceOne(_findBox.Text, _replaceBox.Text, _matchCase.IsChecked == true);
                FindNext();
            }),
            B("Replace all", "Replace every match", () =>
            {
                if (_replaceAll is null || _findBox.Text.Length == 0) return;
                var n = _replaceAll(_findBox.Text, _replaceBox.Text, _matchCase.IsChecked == true);
                _findInfo.Text = "";
                Status(n == 0 ? "No matches" : n == 1 ? "Replaced 1 match" : $"Replaced {n} matches");
            }));
        _replacePart = replace;
        var row = new WrapPanel { Margin = new Thickness(10, 5, 10, 5) };
        row.Children.Add(L("Find"));
        row.Children.Add(_findBox);
        row.Children.Add(B("", "Previous match (Shift+F3)", () => FindNext(true), glyph: true));
        row.Children.Add(B("", "Next match (Enter / F3)", () => FindNext(), glyph: true));
        row.Children.Add(_matchCase);
        row.Children.Add(replace);
        row.Children.Add(_findInfo);
        var close = B("", "Close (Esc)", HideFind, glyph: true);
        var dock = new DockPanel();
        DockPanel.SetDock(close, Dock.Right);
        dock.Children.Add(close);
        dock.Children.Add(row);
        _findBar = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = dock };
        _findBar.SetResourceReference(Border.BackgroundProperty, "B.Panel");
        _findBar.SetResourceReference(Border.BorderBrushProperty, "B.Divider");
        _tools.Children.Insert(0, _findBar);
    }

    /// <summary>Asks for a line of text (sheet name, link address, …). Null = cancelled.</summary>
    private string? Prompt(string title, string label, string initial = "")
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 6, 0, 14), Padding = new Thickness(6, 4, 6, 4) };
        AutomationName(box, label);
        var ok = new Button { Content = "OK", IsDefault = true, Style = (Style)Application.Current.FindResource("PrimaryButton"), Padding = new Thickness(22, 6, 22, 6) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Style = (Style)Application.Current.FindResource("LinkButton"), Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
        var text = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
        var buttons = Row(cancel, ok);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        panel.Children.Add(text);
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        var w = new Window
        {
            Title = title, Owner = this, Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Content = panel,
            Style = (Style)Application.Current.FindResource("WindowBase"),
        };
        w.SetResourceReference(BackgroundProperty, "B.Surface");
        ok.Click += (_, _) => w.DialogResult = true;
        w.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return w.ShowDialog() == true ? box.Text : null;
    }
}
