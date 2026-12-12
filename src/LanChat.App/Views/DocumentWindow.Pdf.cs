using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanChat.Docs;
using LanChat.Docs.Print;

namespace LanChat.App.Views;

/// <summary>PDF: virtualized page list, thumbnails, go to page, fit width / page, rotate, print.</summary>
public sealed partial class DocumentWindow
{
    private sealed class PageVM(PdfDoc pdf, int index, Size size, Func<double> zoom, Func<int> rotation, Action<PageVM> rendered) : INotifyPropertyChanged
    {
        private ImageSource? _image;
        private double _renderedAt;
        private bool _busy;
        public event PropertyChangedEventHandler? PropertyChanged;
        public int Index => index;
        public string Label => (index + 1).ToString();
        private bool Turned => rotation() is 90 or 270;
        /// <summary>Size on screen (after rotation).</summary>
        public double Width => (Turned ? size.Height : size.Width) * zoom();
        public double Height => (Turned ? size.Width : size.Height) * zoom();
        /// <summary>Size of the unrotated picture.</summary>
        public double ImageWidth => size.Width * zoom();
        public double ImageHeight => size.Height * zoom();
        public double Angle => rotation();

        public ImageSource? Image
        {
            get
            {
                if (!_busy && (_image is null || ImageWidth > _renderedAt * 1.3 || ImageWidth < _renderedAt / 2)) _ = Render();
                return _image;
            }
        }

        private async Task Render()
        {
            _busy = true;
            try
            {
                var w = ImageWidth;
                _image = await pdf.RenderAsync(index, w);
                _renderedAt = w;
                PropertyChanged?.Invoke(this, new(nameof(Image)));
                rendered(this);
            }
            catch { /* page failed: stays blank */ }
            finally { _busy = false; }
        }

        public void DropButton()
        {
            if (_image is null) return;
            _image = null;
            _renderedAt = 0;
        }

        public void Resized()
        {
            foreach (var p in new[] { nameof(Width), nameof(Height), nameof(ImageWidth), nameof(ImageHeight), nameof(Angle), nameof(Image) })
                PropertyChanged?.Invoke(this, new(p));
        }
    }

    /// <summary>Thumbnail of a page (rendered once, small).</summary>
    private sealed class ThumbVM(PdfDoc pdf, int index, Size size, Func<int> rotation) : INotifyPropertyChanged
    {
        private ImageSource? _image;
        private bool _started;
        public event PropertyChangedEventHandler? PropertyChanged;
        public int Index => index;
        public string Label => (index + 1).ToString();
        private bool Turned => rotation() is 90 or 270;
        /// <summary>Size of the thumbnail (turned with the pages).</summary>
        public double Width => 104;
        public double Height => 104 * (Turned ? size.Width / Math.Max(1, size.Height) : size.Height / Math.Max(1, size.Width));
        public double ImageWidth => Turned ? Height : Width;
        public double ImageHeight => Turned ? Width : Height;
        public double Angle => rotation();

        public void Resized()
        {
            foreach (var p in new[] { nameof(Height), nameof(ImageWidth), nameof(ImageHeight), nameof(Angle) })
                PropertyChanged?.Invoke(this, new(p));
        }

        public ImageSource? Image
        {
            get
            {
                if (!_started) { _started = true; _ = Render(); }
                return _image;
            }
        }

        private async Task Render()
        {
            try
            {
                _image = await pdf.RenderAsync(index, 104);
                PropertyChanged?.Invoke(this, new(nameof(Image)));
            }
            catch { /* blank thumbnail */ }
        }
    }

    private const string PdfListXaml = """
        <ItemsControl xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      VirtualizingPanel.IsVirtualizing="True" VirtualizingPanel.ScrollUnit="Pixel" VirtualizingPanel.VirtualizationMode="Standard">
            <ItemsControl.Template>
                <ControlTemplate TargetType="ItemsControl">
                    <ScrollViewer CanContentScroll="True" HorizontalScrollBarVisibility="Auto" VerticalScrollBarVisibility="Auto" Focusable="False">
                        <ItemsPresenter Margin="0,16,0,16" />
                    </ScrollViewer>
                </ControlTemplate>
            </ItemsControl.Template>
            <ItemsControl.ItemsPanel>
                <ItemsPanelTemplate><VirtualizingStackPanel /></ItemsPanelTemplate>
            </ItemsControl.ItemsPanel>
            <ItemsControl.ItemTemplate>
                <DataTemplate>
                    <Border Background="White" Width="{Binding Width}" Height="{Binding Height}" Margin="0,0,0,14" HorizontalAlignment="Center"
                            BorderBrush="#D1D7DB" BorderThickness="1">
                        <Image Source="{Binding Image}" Stretch="Fill" Width="{Binding ImageWidth}" Height="{Binding ImageHeight}">
                            <Image.LayoutTransform>
                                <RotateTransform Angle="{Binding Angle}" />
                            </Image.LayoutTransform>
                        </Image>
                    </Border>
                </DataTemplate>
            </ItemsControl.ItemTemplate>
        </ItemsControl>
        """;

    private const string ThumbListXaml = """
        <ListBox xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                 VirtualizingPanel.IsVirtualizing="True" VirtualizingPanel.ScrollUnit="Pixel" ScrollViewer.HorizontalScrollBarVisibility="Disabled"
                 BorderThickness="0" Width="150">
            <ListBox.ItemContainerStyle>
                <Style TargetType="ListBoxItem">
                    <Setter Property="Padding" Value="0" />
                    <Setter Property="Margin" Value="0,4" />
                    <Setter Property="HorizontalContentAlignment" Value="Center" />
                    <Setter Property="Cursor" Value="Hand" />
                    <Setter Property="Template">
                        <Setter.Value>
                            <ControlTemplate TargetType="ListBoxItem">
                                <Border x:Name="bd" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" BorderThickness="2" BorderBrush="Transparent" CornerRadius="4" Padding="6,6,6,2">
                                    <ContentPresenter HorizontalAlignment="Center" />
                                </Border>
                                <ControlTemplate.Triggers>
                                    <Trigger Property="IsSelected" Value="True">
                                        <Setter TargetName="bd" Property="BorderBrush" Value="{DynamicResource B.Primary}" />
                                        <Setter TargetName="bd" Property="Background" Value="{DynamicResource B.Selected}" />
                                    </Trigger>
                                    <Trigger Property="IsMouseOver" Value="True">
                                        <Setter TargetName="bd" Property="Background" Value="{DynamicResource B.Hover}" />
                                    </Trigger>
                                </ControlTemplate.Triggers>
                            </ControlTemplate>
                        </Setter.Value>
                    </Setter>
                </Style>
            </ListBox.ItemContainerStyle>
            <ListBox.ItemTemplate>
                <DataTemplate>
                    <StackPanel>
                        <Border Background="White" Width="{Binding Width}" Height="{Binding Height}" BorderBrush="#C8D1D6" BorderThickness="1">
                            <Image Source="{Binding Image}" Stretch="Fill" Width="{Binding ImageWidth}" Height="{Binding ImageHeight}">
                                <Image.LayoutTransform>
                                    <RotateTransform Angle="{Binding Angle}" />
                                </Image.LayoutTransform>
                            </Image>
                        </Border>
                        <TextBlock Text="{Binding Label}" HorizontalAlignment="Center" Margin="0,3,0,0" FontSize="11.5" Foreground="{DynamicResource B.Text2}" />
                    </StackPanel>
                </DataTemplate>
            </ListBox.ItemTemplate>
        </ListBox>
        """;

    private async Task ShowPdf()
    {
        var pdf = await PdfDoc.LoadAsync(_source);
        _owned.Add(pdf);
        var rotation = 0;
        var live = new LinkedList<PageVM>();
        void Rendered(PageVM p)
        {
            live.Remove(p);
            live.AddFirst(p);
            while (live.Count > 12) { live.Last!.Value.DropButton(); live.RemoveLast(); }
        }
        var pages = new List<PageVM>();
        var thumbs = new List<ThumbVM>();
        double maxW = 1, maxH = 1;
        for (var i = 0; i < pdf.PageCount; i++)
        {
            var size = pdf.PageSize(i);
            maxW = Math.Max(maxW, size.Width);
            maxH = Math.Max(maxH, size.Height);
            pages.Add(new PageVM(pdf, i, size, () => _zoom, () => rotation, Rendered));
            thumbs.Add(new ThumbVM(pdf, i, size, () => rotation));
        }
        var list = (ItemsControl)XamlReader.Parse(PdfListXaml);
        list.SetResourceReference(BackgroundProperty, "B.Canvas");
        list.ItemsSource = pages;
        AutomationName(list, "Pages");
        var thumbList = (ListBox)XamlReader.Parse(ThumbListXaml);
        thumbList.SetResourceReference(BackgroundProperty, "B.Panel");
        thumbList.ItemsSource = thumbs;
        thumbList.Visibility = pages.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        AutomationName(thumbList, "Thumbnails");
        var thumbBorder = new Border { BorderThickness = new Thickness(0, 0, 1, 0), Child = thumbList, Visibility = thumbList.Visibility };
        thumbBorder.SetResourceReference(Border.BorderBrushProperty, "B.Divider");
        var dock = new DockPanel();
        DockPanel.SetDock(thumbBorder, Dock.Left);
        dock.Children.Add(thumbBorder);
        dock.Children.Add(list);
        _body.Content = dock;

        ScrollViewer? sv = null;
        var current = 0;
        var syncing = false;
        var pageBox = new TextBox { Width = 44, TextAlignment = TextAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Height = 26, ToolTip = "Page number — type and press Enter" };
        AutomationName(pageBox, "Page number");
        double OffsetOf(int index)
        {
            double y = 0;
            for (var i = 0; i < index && i < pages.Count; i++) y += pages[i].Height + 14;
            return y;
        }
        void GoTo(int index)
        {
            index = Math.Clamp(index, 0, pages.Count - 1);
            sv?.ScrollToVerticalOffset(OffsetOf(index));
        }
        void Current(int n)
        {
            current = n;
            pageBox.Text = (n + 1).ToString();
            Status($"Page {n + 1} of {pages.Count}");
            if (thumbList.SelectedIndex != n)
            {
                syncing = true;
                thumbList.SelectedIndex = n;
                thumbList.ScrollIntoView(thumbs[n]);
                syncing = false;
            }
        }
        list.Loaded += (_, _) =>
        {
            if ((sv = FindChild<ScrollViewer>(list)) is null) return;
            sv.ScrollChanged += (_, _) =>
            {
                double y = 0, mid = sv.VerticalOffset + sv.ViewportHeight / 3;
                var n = 0;
                foreach (var p in pages) { y += p.Height + 14; if (y > mid) break; n++; }
                Current(Math.Min(n, pages.Count - 1));
            };
        };
        thumbList.SelectionChanged += (_, _) => { if (!syncing && thumbList.SelectedIndex >= 0) GoTo(thumbList.SelectedIndex); };
        pageBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (int.TryParse(pageBox.Text, out var n)) GoTo(n - 1);
            e.Handled = true;
        };
        Status($"{pages.Count} page{(pages.Count == 1 ? "" : "s")}");

        double FitWidth() => Math.Clamp(((sv?.ViewportWidth ?? ActualWidth - (thumbBorder.IsVisible ? 170 : 0)) - 40) / (rotation is 90 or 270 ? maxH : maxW), 0.25, 4);
        double FitPage()
        {
            var vh = (sv?.ViewportHeight ?? ActualHeight - 260) - 40;
            var h = rotation is 90 or 270 ? maxW : maxH;
            return Math.Clamp(Math.Min(vh / h, FitWidth()), 0.25, 4);
        }
        // After a zoom or turn: new page sizes, and fresh containers (the virtualizing panel would otherwise keep the
        // old, wider extent and show a needless sideways scroll bar).
        void Relayout()
        {
            var keep = current;
            foreach (var p in pages) p.Resized();
            list.ItemsSource = null;
            list.ItemsSource = pages;
            Dispatcher.BeginInvoke(() => { sv?.ScrollToHorizontalOffset(0); GoTo(keep); }, System.Windows.Threading.DispatcherPriority.Background);
        }
        void Rotate(int by)
        {
            rotation = ((rotation + by) % 360 + 360) % 360;
            foreach (var t in thumbs) t.Resized();
            Relayout();
            Status(rotation == 0 ? "Rotation reset" : $"Rotated {rotation}° (view and print only)");
        }
        void Thumbs(bool on)
        {
            thumbBorder.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            thumbList.Visibility = thumbBorder.Visibility;
        }
        void CopyPage()
        {
            try
            {
                var bmp = Task.Run(() => pdf.RenderPixelsAsync(current, 1600)).GetAwaiter().GetResult();
                Clipboard.SetImage(bmp);
                Status($"Page {current + 1} copied as a picture");
            }
            catch (Exception ex) { Status("Could not copy the page: " + ex.Message); }
        }

        // Ribbon.
        var home = AddTab("Home");
        var nav = AddGroup(home, "Pages");
        var label = new TextBlock { Text = $"of {pages.Count}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, "B.Text2");
        nav.Children.Add(Col(
            Row(Small("", null, "First page (Home)", () => GoTo(0)), Small("", null, "Previous page (Page Up)", () => GoTo(current - 1)),
                pageBox, label,
                Small("", null, "Next page (Page Down)", () => GoTo(current + 1)), Small("", null, "Last page (End)", () => GoTo(pages.Count - 1))),
            new Border { Height = 6 },
            Row(Toggle("", "Thumbnails", "Show page thumbnails", Thumbs) is var t ? Check(t, pages.Count > 1) : null!)));
        var zoom = AddGroup(home, "Zoom");
        zoom.Children.Add(Big("", "Fit width", "Fit the page width to the window", () => Zoom(FitWidth())));
        zoom.Children.Add(Big("", "Fit page", "Show a whole page", () => Zoom(FitPage())));
        zoom.Children.Add(Col(
            Small("", "100%", "Actual size", () => Zoom(1)),
            Small("", "Zoom in", "Zoom in (Ctrl +)", () => Zoom(_zoom * 1.2)),
            Small("", "Zoom out", "Zoom out (Ctrl −)", () => Zoom(_zoom / 1.2))));
        var rotate = AddGroup(home, "Rotate");
        rotate.Children.Add(Col(
            Small("", "Rotate left", "Rotate all pages 90° to the left", () => Rotate(-90)),
            Small("", "Rotate right", "Rotate all pages 90° to the right", () => Rotate(90))));
        var tools = AddGroup(home, "Tools");
        tools.Children.Add(Big("", "Copy page", "Copy the current page as a picture", CopyPage));
        tools.Children.Add(Big("", "Print", "Print (Ctrl+P)", ShowPrint));

        list.ContextMenu = new ContextMenu();
        list.ContextMenuOpening += (_, _) =>
        {
            var m = list.ContextMenu;
            m.Items.Clear();
            m.Items.Add(Mi("Zoom in", "", () => Zoom(_zoom * 1.2), "Ctrl +"));
            m.Items.Add(Mi("Zoom out", "", () => Zoom(_zoom / 1.2), "Ctrl −"));
            m.Items.Add(Mi("Fit width", "", () => Zoom(FitWidth())));
            m.Items.Add(Mi("Fit page", "", () => Zoom(FitPage())));
            m.Items.Add(new Separator());
            m.Items.Add(Mi("Rotate left", "", () => Rotate(-90)));
            m.Items.Add(Mi("Rotate right", "", () => Rotate(90)));
            m.Items.Add(new Separator());
            m.Items.Add(Mi($"Copy page {current + 1} as picture", "", CopyPage));
            m.Items.Add(Mi("Print…", "", ShowPrint, "Ctrl+P"));
            m.Items.Add(Mi("Save to Downloads", "", () => { if (_host.SaveOriginal() is { } p) Status("Saved to " + Pretty(p), p); }));
        };
        list.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.PageDown && Keyboard.Modifiers == ModifierKeys.Control) { GoTo(current + 1); e.Handled = true; }
            else if (e.Key == Key.PageUp && Keyboard.Modifiers == ModifierKeys.Control) { GoTo(current - 1); e.Handled = true; }
        };

        Printable(() => PrintJob.ForPdf(pdf, _host.FileName, rotation));
        Zoomable(_ => { if (sv is not null) Relayout(); else foreach (var p in pages) p.Resized(); }, Math.Clamp((ActualWidth - (pages.Count > 1 ? 210 : 60)) / maxW, 0.3, 1.5));
        Current(0);
    }

    private static T Check<T>(T toggle, bool on) where T : System.Windows.Controls.Primitives.ToggleButton
    {
        toggle.IsChecked = on;
        return toggle;
    }
}
