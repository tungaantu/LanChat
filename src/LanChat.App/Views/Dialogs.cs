using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using LanChat.App.Helpers;
using LanChat.App.ViewModels;
using LanChat.Core.Engine;

namespace LanChat.App.Views;

/// <summary>Searchable multi-select list of people or chats (forward, add members).</summary>
public sealed class PickerWindow : Window
{
    private readonly List<PickVM> _all;
    private readonly ListBox _list;
    private readonly Button _ok;

    private PickerWindow(string title, List<PickVM> items, bool multi)
    {
        _all = items;
        Title = title;
        Width = 440;
        Height = Math.Min(620, SystemParameters.WorkArea.Height - 40);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Style = (Style)FindResource("WindowBase");
        SetResourceReference(BackgroundProperty, "B.Surface");

        var root = new DockPanel();
        var header = new Border { Height = 60 };
        header.SetResourceReference(Border.BackgroundProperty, "B.Primary");
        var headerText = new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(22, 0, 0, 0) };
        headerText.SetResourceReference(TextBlock.ForegroundProperty, "B.OnPrimary");
        header.Child = headerText;
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var search = new TextBox { Style = (Style)FindResource("SearchBox"), Tag = "Search", Margin = new Thickness(12, 10, 12, 8) };
        DockPanel.SetDock(search, Dock.Top);
        root.Children.Add(search);

        var footer = new DockPanel { Margin = new Thickness(16, 10, 16, 14) };
        _ok = new Button { Content = multi ? "Send" : "OK", Style = (Style)FindResource("PrimaryButton"), Padding = new Thickness(26, 8, 26, 8), IsEnabled = false, IsDefault = true };
        if (title.StartsWith("Add", StringComparison.Ordinal)) _ok.Content = "Add";
        _ok.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", Style = (Style)FindResource("LinkButton"), Padding = new Thickness(14, 8, 14, 8), IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel);
        buttons.Children.Add(_ok);
        footer.Children.Add(buttons);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        _list = new ListBox { BorderThickness = new Thickness(0), ItemContainerStyle = (Style)FindResource("ChatListItem") };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        _list.ItemTemplate = BuildTemplate();
        _list.ItemsSource = items;
        root.Children.Add(_list);

        if (items.Count == 0)
            root.Children.Add(new TextBlock { Text = "Nobody to show yet.", Style = (Style)FindResource("Hint"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 40, 0, 0) });

        foreach (var it in items)
            it.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PickVM.IsChecked)) _ok.IsEnabled = _all.Any(x => x.IsChecked); };

        search.TextChanged += (_, _) =>
        {
            var q = search.Text.Trim();
            _list.ItemsSource = q.Length == 0 ? _all : _all.Where(x => x.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToList();
        };
        _list.MouseLeftButtonUp += (_, e) =>
        {
            if (FindItem(e.OriginalSource as DependencyObject) is { } vm) vm.IsChecked = !vm.IsChecked;
        };
        Content = root;
        Loaded += (_, _) => search.Focus();
    }

    private static PickVM? FindItem(DependencyObject? d)
    {
        while (d is not null)
        {
            if (d is ListBoxItem { DataContext: PickVM vm }) return vm;
            d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return null;
    }

    private DataTemplate BuildTemplate()
    {
        var grid = new FrameworkElementFactory(typeof(Grid));
        grid.SetValue(HeightProperty, 62.0);
        grid.SetValue(BackgroundProperty, Brushes.Transparent);
        var c0 = new FrameworkElementFactory(typeof(ColumnDefinition)); c0.SetValue(ColumnDefinition.WidthProperty, new GridLength(52));
        var c1 = new FrameworkElementFactory(typeof(ColumnDefinition)); c1.SetValue(ColumnDefinition.WidthProperty, new GridLength(62));
        var c2 = new FrameworkElementFactory(typeof(ColumnDefinition));
        grid.AppendChild(c0); grid.AppendChild(c1); grid.AppendChild(c2);

        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetValue(StyleProperty, FindResource("GreenCheck"));
        check.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        check.SetValue(IsHitTestVisibleProperty, false);
        check.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, new Binding(nameof(PickVM.IsChecked)) { Mode = BindingMode.TwoWay });
        grid.AppendChild(check);

        var av = new FrameworkElementFactory(typeof(AvatarView));
        av.SetValue(Grid.ColumnProperty, 1);
        av.SetValue(WidthProperty, 42.0);
        av.SetValue(HeightProperty, 42.0);
        av.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
        av.SetBinding(AvatarView.SourceProperty, new Binding(nameof(PickVM.Avatar)));
        av.SetBinding(AvatarView.TextProperty, new Binding(nameof(PickVM.Title)));
        av.SetBinding(AvatarView.KeyProperty, new Binding(nameof(PickVM.ColorKey)));
        av.SetBinding(AvatarView.RemoteProperty, new Binding(nameof(PickVM.Remote)));
        av.SetBinding(AvatarView.IsGroupProperty, new Binding(nameof(PickVM.IsGroup)));
        av.SetBinding(AvatarView.OnlineProperty, new Binding(nameof(PickVM.Online)));
        grid.AppendChild(av);

        var sp = new FrameworkElementFactory(typeof(StackPanel));
        sp.SetValue(Grid.ColumnProperty, 2);
        sp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var t1 = new FrameworkElementFactory(typeof(TextBlock));
        t1.SetBinding(TextBlock.TextProperty, new Binding(nameof(PickVM.Title)));
        t1.SetValue(TextBlock.FontSizeProperty, 15.5);
        t1.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        var t2 = new FrameworkElementFactory(typeof(TextBlock));
        t2.SetBinding(TextBlock.TextProperty, new Binding(nameof(PickVM.Subtitle)));
        t2.SetValue(TextBlock.FontSizeProperty, 13.0);
        t2.SetResourceReference(TextBlock.ForegroundProperty, "B.Text2");
        t2.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        sp.AppendChild(t1);
        sp.AppendChild(t2);
        grid.AppendChild(sp);
        return new DataTemplate { VisualTree = grid };
    }

    public static List<string> Pick(Window? owner, string title, List<PickVM> items, bool multi)
    {
        var w = new PickerWindow(title, items, multi);
        if (owner is { IsVisible: true }) w.Owner = owner;
        else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return w.ShowDialog() == true ? items.Where(i => i.IsChecked).Select(i => i.Id).ToList() : [];
    }
}

/// <summary>Per-recipient delivered/read status of one of my messages.</summary>
public static class MessageInfoWindow
{
    public static void Show(Window owner, ChatNode node, MessageVM m)
    {
        var info = node.GetMessageInfo(m.Id);
        var w = new Window
        {
            Title = "Message info", Width = 440, SizeToContent = SizeToContent.Height, MaxHeight = Math.Min(680, SystemParameters.WorkArea.Height - 40),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = owner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, Style = (Style)owner.FindResource("WindowBase"),
        };
        w.SetResourceReference(Window.BackgroundProperty, "B.Panel");
        var root = new StackPanel();
        var preview = new Border
        {
            Background = (Brush)owner.FindResource("B.Outgoing"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(20, 18, 20, 14), HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 340,
        };
        preview.Child = new TextBlock { Text = (m.HasText ? m.Text : "📎 " + m.FileName) + "   " + m.Time, TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        root.Children.Add(preview);

        void Section(string title, string glyph, Brush brush, IEnumerable<(string Name, string? Note)> people)
        {
            var list = people.ToList();
            var box = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            box.SetResourceReference(Panel.BackgroundProperty, "B.Surface");
            var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(22, 14, 22, 8) };
            head.Children.Add(new TextBlock { Text = glyph, Style = (Style)owner.FindResource("Glyph"), Foreground = brush, FontSize = 14, Margin = new Thickness(0, 0, 10, 0) });
            head.Children.Add(new TextBlock { Text = title, Foreground = (Brush)owner.FindResource("B.PrimaryDark"), FontSize = 14 });
            box.Children.Add(head);
            if (list.Count == 0)
                box.Children.Add(new TextBlock { Text = "—", Margin = new Thickness(46, 0, 22, 14), Foreground = (Brush)owner.FindResource("B.Text2") });
            foreach (var (name, note) in list)
            {
                box.Children.Add(new TextBlock { Text = name, FontSize = 15, Margin = new Thickness(46, 2, 22, note is null ? 6 : 0) });
                if (note is not null)
                    box.Children.Add(new TextBlock
                    {
                        Text = note, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(46, 1, 22, 8),
                        Foreground = (Brush)owner.FindResource("B.Text2"),
                    });
            }
            box.Children.Add(new Border { Height = 6 });
            root.Children.Add(box);
        }

        var blue = (Brush)owner.FindResource("B.Blue");
        var gray = (Brush)owner.FindResource("B.Text2");
        Section("Read by", "\uE73E", blue, info.Where(i => i.Read).Select(i => (i.Name, (string?)null)));
        Section("Delivered to", "\uE73E", gray, info.Where(i => i.Delivered && !i.Read).Select(i => (i.Name, (string?)null)));
        Section("Not delivered yet", "\uE823", gray, info.Where(i => !i.Delivered).Select(i => (i.Name, i.Note)));
        var legend = new TextBlock
        {
            Margin = new Thickness(22, 0, 22, 16), FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = gray,
            Text = "Ticks:  🕐 only on this PC  ·  ✓ left this PC (a colleague's PC has it)  ·  ✓☁ saved in the internet sync for everyone still waiting  ·  ✓✓ delivered to everyone  ·  blue ✓✓ read by everyone",
        };
        root.Children.Add(legend);
        w.Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        w.ShowDialog();
    }
}
