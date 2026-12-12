using System.ComponentModel;
using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using LanChat.Docs;
using LanChat.Docs.Print;

namespace LanChat.App.Views;

/// <summary>
/// Shows a cell's formatting in the grid. Set through a binding (row + per-sheet version) so only realized
/// cells look their format up, and a format change re-applies by bumping the version.
/// </summary>
public static class SheetFmt
{
    public static readonly DependencyProperty FormatProperty = DependencyProperty.RegisterAttached(
        "Format", typeof(object), typeof(SheetFmt), new PropertyMetadata(null, OnChanged));

    public static void SetFormat(DependencyObject d, object? v) => d.SetValue(FormatProperty, v);
    public static object? GetFormat(DependencyObject d) => d.GetValue(FormatProperty);

    private static readonly Dictionary<string, Brush> Cache = [];

    internal static Brush BrushOf(string hex)
    {
        if (!Cache.TryGetValue(hex, out var b))
        {
            b = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex));
            b.Freeze();
            Cache[hex] = b;
        }
        return b;
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var look = e.NewValue as CellLook;
        var f = look?.Format ?? e.NewValue as CellFormat ?? CellFormat.Default;
        switch (d)
        {
            case TextBlock t:
                t.FontWeight = f.Bold ? FontWeights.Bold : FontWeights.Normal;
                t.FontStyle = f.Italic ? FontStyles.Italic : FontStyles.Normal;
                if (f.Underline || f.Strike)
                {
                    var deco = new TextDecorationCollection();
                    if (f.Underline) deco.Add(TextDecorations.Underline);
                    if (f.Strike) deco.Add(TextDecorations.Strikethrough);
                    t.TextDecorations = deco;
                }
                else t.TextDecorations = null;
                if (f.Font is { } font) t.FontFamily = new FontFamily(font); else t.ClearValue(TextBlock.FontFamilyProperty);
                if (f.Size > 0) t.FontSize = f.Size * 96 / 72; else t.ClearValue(TextBlock.FontSizeProperty);
                if (f.Color is { } c) t.Foreground = BrushOf(c); else t.ClearValue(TextBlock.ForegroundProperty);
                t.TextAlignment = f.EffectiveAlign switch { HAlign.Center => TextAlignment.Center, HAlign.Right => TextAlignment.Right, _ => TextAlignment.Left };
                t.VerticalAlignment = f.VAlign switch { VAlign.Top => VerticalAlignment.Top, VAlign.Center => VerticalAlignment.Center, _ => VerticalAlignment.Bottom };
                t.TextWrapping = f.Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
                // Like Excel, text runs on into empty cells to its right (a negative margin lets it draw past the cell).
                var spill = look?.Overflow ?? 0;
                t.TextTrimming = f.Wrap || spill > 0 ? TextTrimming.None : TextTrimming.CharacterEllipsis;
                if (spill > 0) t.Margin = new Thickness(0, 0, -spill, 0); else t.ClearValue(FrameworkElement.MarginProperty);
                break;
            case DataGridCell cell:
                if (f.Fill is { } fill) cell.Background = BrushOf(fill); else cell.ClearValue(Control.BackgroundProperty);
                if (f.Borders != Edges.None)
                {
                    var w = f.ThickBorders ? 2 : 1;
                    cell.BorderBrush = Brushes.Black;
                    cell.BorderThickness = new Thickness(f.Borders.HasFlag(Edges.Left) ? w : 0, f.Borders.HasFlag(Edges.Top) ? w : 0,
                        f.Borders.HasFlag(Edges.Right) ? w : 0, f.Borders.HasFlag(Edges.Bottom) ? w : 0);
                }
                else
                {
                    cell.ClearValue(Control.BorderBrushProperty);
                    cell.ClearValue(Control.BorderThicknessProperty);
                }
                break;
        }
    }
}

/// <summary>A cell's format plus how far (px) its text may run on into empty cells to the right.</summary>
public sealed record CellLook(CellFormat Format, double Overflow);

public sealed partial class DocumentWindow
{
    private async Task ShowSheet()
    {
        var doc = await Task.Run(() => SheetDoc.Load(_source));
        _owned.Add(doc);
        var editor = new SheetEditor(this, doc);
        editor.Build();

        var notes = doc.Notes.ToList();
        if (doc.ReadOnlyReason is { } why) notes.Insert(0, why);
        Banner(notes.Count > 0 ? string.Join("  ", notes) : null);
        if (doc.ReadOnlyReason is null) Editable(path => { doc.Save(path); return Task.CompletedTask; });
        Printable(() => PrintJob.ForSheet(doc, editor.SheetIndex, _host.FileName));
        Searchable(editor.Find, doc.ReadOnlyReason is null ? editor.ReplaceOne : null, doc.ReadOnlyReason is null ? editor.ReplaceAll : null);
        Zoomable(editor.Zoom, 1);
        Status(doc.ReadOnlyReason is not null ? "View only" : doc.IsCsv
            ? "CSV keeps values only: formatting can't be saved in a CSV file. Double-click a cell or start typing to edit."
            : "Double-click a cell or start typing to edit; start with = for a formula. Right-click for more.");
    }

    /// <summary>The workbook grids, formula bar, sheet tabs and the Excel ribbon.</summary>
    private sealed class SheetEditor(DocumentWindow w, SheetDoc doc)
    {
        private sealed class Version : INotifyPropertyChanged
        {
            public int Value { get; private set; }
            public void Bump() { Value++; PropertyChanged?.Invoke(this, new(nameof(Value))); }
            public event PropertyChangedEventHandler? PropertyChanged;
        }

        private sealed class FormatConverter(SheetDoc doc, Func<int> sheet) : IMultiValueConverter
        {
            public object? Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
            {
                if (values.Length == 0 || values[0] is not DataRowView row || parameter is not int col) return CellFormat.Default;
                var s = sheet();
                if (s < 0 || s >= doc.Sheets.Count || row.Row.Table != doc.Sheets[s].Table) return CellFormat.Default;
                var sh = doc.Sheets[s];
                var t = sh.Table;
                var r = t.Rows.IndexOf(row.Row);
                if (r < 0) return CellFormat.Default;
                var f = doc.GetFormat(s, r, col);
                // How far left-aligned text may run on: across the empty cells to its right (numbers never do).
                double spill = 0;
                if (!f.Wrap && !f.IsNumber && f.EffectiveAlign == HAlign.Left && row.Row[col] is string { Length: > 0 } && doc.MergeAt(s, r, col) is null)
                    for (var c = col + 1; c < t.Columns.Count && c <= col + 20; c++)
                    {
                        if (row.Row[c] is string { Length: > 0 } || doc.MergeAt(s, r, c) is not null) break;
                        spill += c < sh.ColumnWidths.Length ? sh.ColumnWidths[c] : doc.DefaultColumnPixels;
                    }
                return spill > 0 ? new CellLook(f, spill) : f;
            }

            public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) => throw new NotSupportedException();
        }

        private sealed class SheetView
        {
            public required DataGrid Grid { get; init; }
            public required Version Version { get; init; }
            public required ToggleButton Tab { get; set; }
        }

        private readonly bool _readOnly = doc.ReadOnlyReason is not null;
        private readonly List<SheetView?> _views = [];
        private readonly ContentControl _host = new() { Focusable = false };
        private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal };
        private readonly TextBlock _cellRef = new() { Width = 70, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0) };
        private readonly TextBox _formula = new()
        {
            FontFamily = new FontFamily("Consolas, Segoe UI"), FontSize = 13.5, Padding = new Thickness(6, 3, 6, 3), VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "Value or formula of the selected cell (start with = for a formula). Enter to apply.",
        };
        private readonly ScaleTransform _scale = new(1, 1);
        private readonly List<FrameworkElement> _formatControls = [];
        private bool _gridlines = true, _freeze, _updating;
        private int _sheet;
        private (int Row, int Col)? _current;
        private ComboBox? _fonts, _sizes, _numbers;
        private ToggleButton? _bold, _italic, _under, _strike, _wrap;
        private readonly Dictionary<HAlign, ToggleButton> _h = [];
        private readonly Dictionary<VAlign, ToggleButton> _v = [];

        public int SheetIndex => _sheet;
        private SheetDoc.Sheet Sheet => doc.Sheets[_sheet];
        private DataGrid? Grid => _sheet < _views.Count ? _views[_sheet]?.Grid : null;

        public void Build()
        {
            // Formula bar.
            _formula.IsReadOnly = _readOnly;
            AutomationName(_formula, "Formula bar");
            AutomationName(_cellRef, "Cell");
            _cellRef.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            var fx = new TextBlock { Text = "fx", FontStyle = FontStyles.Italic, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            fx.SetResourceReference(TextBlock.ForegroundProperty, "B.Muted");
            var bar = new DockPanel { Margin = new Thickness(0, 5, 12, 5) };
            DockPanel.SetDock(_cellRef, Dock.Left);
            DockPanel.SetDock(fx, Dock.Left);
            bar.Children.Add(_cellRef);
            bar.Children.Add(fx);
            bar.Children.Add(_formula);
            var barBorder = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = bar };
            barBorder.SetResourceReference(Border.BackgroundProperty, "B.Surface");
            barBorder.SetResourceReference(Border.BorderBrushProperty, "B.Divider");
            w._tools.Children.Add(barBorder);
            _formula.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape && _current is var (r0, c0)) { _formula.Text = doc.GetInput(_sheet, r0, c0); Grid?.Focus(); e.Handled = true; return; }
                if (e.Key != Key.Enter || _readOnly || _current is not var (r, c)) return;
                e.Handled = true;
                if (Set(r, c, _formula.Text)) SelectCell(Math.Min(r + 1, Sheet.Table.Rows.Count - 1), c);
            };

            // Sheet tabs (bottom) and the grid area.
            for (var i = 0; i < doc.Sheets.Count; i++) _views.Add(null);
            var addSheet = new Button
            {
                Content = Glyph("", 12), Style = (Style)Application.Current.FindResource("RibbonButton"), Padding = new Thickness(8, 4, 8, 4),
                ToolTip = doc.CanManageSheets ? "New sheet" : "A CSV file has a single sheet", IsEnabled = doc.CanManageSheets, Margin = new Thickness(6, 2, 0, 2),
            };
            ToolTipService.SetShowOnDisabled(addSheet, true);
            AutomationName(addSheet, "New sheet");
            addSheet.Click += (_, _) => AddSheet();
            var tabsRow = new StackPanel { Orientation = Orientation.Horizontal };
            tabsRow.Children.Add(_tabStrip);
            tabsRow.Children.Add(addSheet);
            var tabScroll = new ScrollViewer { Content = tabsRow, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
            var tabBar = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(8, 2, 8, 2), Child = tabScroll };
            tabBar.SetResourceReference(Border.BackgroundProperty, "B.Panel");
            tabBar.SetResourceReference(Border.BorderBrushProperty, "B.Divider");
            var dock = new DockPanel();
            DockPanel.SetDock(tabBar, Dock.Bottom);
            dock.Children.Add(tabBar);
            dock.Children.Add(_host);
            w._body.Content = dock;
            RebuildTabs();
            ShowSheet(0);
            BuildRibbon();
        }

        // ───────────── sheets ─────────────

        private void RebuildTabs()
        {
            _tabStrip.Children.Clear();
            for (var i = 0; i < doc.Sheets.Count; i++)
            {
                var index = i;
                var tab = new ToggleButton
                {
                    Content = new TextBlock { Text = doc.Sheets[i].Name, Margin = new Thickness(4, 0, 4, 0) }, Style = (Style)Application.Current.FindResource("RibbonToggle"),
                    Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 2, 0), IsChecked = i == _sheet, MinWidth = 60,
                    ToolTip = "Right-click to rename, insert or delete sheets", ContextMenu = new ContextMenu(),
                };
                AutomationName(tab, "Sheet " + doc.Sheets[i].Name);
                tab.Click += (_, _) => ShowSheet(index);
                tab.ContextMenuOpening += (_, _) =>
                {
                    var m = tab.ContextMenu!;
                    m.Items.Clear();
                    var can = doc.CanManageSheets;
                    m.Items.Add(Mi("Insert sheet", "", () => AddSheet(index), enabled: can));
                    m.Items.Add(Mi("Rename…", "", () => RenameSheet(index), enabled: can));
                    m.Items.Add(Mi("Delete", "", () => DeleteSheet(index), enabled: can && doc.Sheets.Count > 1));
                    m.Items.Add(new Separator());
                    m.Items.Add(Mi("Print this sheet…", "", () => { ShowSheet(index); w.ShowPrint(); }));
                };
                tab.MouseDoubleClick += (_, _) => { if (doc.CanManageSheets) RenameSheet(index); };
                if (_sheet < _views.Count && _views[i] is { } v) v.Tab = tab;
                _tabStrip.Children.Add(tab);
            }
        }

        private void ShowSheet(int index)
        {
            if (index < 0 || index >= doc.Sheets.Count) return;
            _sheet = index;
            for (var i = 0; i < _tabStrip.Children.Count; i++) ((ToggleButton)_tabStrip.Children[i]).IsChecked = i == index;
            var view = _views[index] ??= CreateView(index);
            _host.Content = view.Grid;
            _current = null;
            _cellRef.Text = "";
            _formula.Text = "";
            if (Sheet.Truncated) w.Status($"“{Sheet.Name}” is large: part of it is shown; the rest is kept as is.");
            w.Dispatcher.BeginInvoke(() => { if (Sheet.Table.Rows.Count > 0 && view.Grid.Columns.Count > 0 && view.Grid.CurrentCell.Item is null) SelectCell(0, 0); },
                System.Windows.Threading.DispatcherPriority.Background);
        }

        private void AddSheet(int? after = null)
        {
            try
            {
                var i = doc.AddSheet(after ?? _sheet);
                _views.Insert(i, null);
                w.MarkDirty();
                RebuildTabs();
                ShowSheet(i);
            }
            catch (DocException ex) { MessageBox.Show(w, ex.Message, "LanChat"); }
        }

        private void RenameSheet(int index)
        {
            if (w.Prompt("Rename sheet", "Sheet name:", doc.Sheets[index].Name.Replace(" (hidden)", "")) is not { } name) return;
            try
            {
                doc.RenameSheet(index, name);
                w.MarkDirty();
                RebuildTabs();
            }
            catch (DocException ex) { MessageBox.Show(w, ex.Message, "LanChat"); }
        }

        private void DeleteSheet(int index)
        {
            if (MessageBox.Show(w, $"Delete the sheet “{doc.Sheets[index].Name}”? Formulas that refer to it will show #REF!.", "Delete sheet",
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
            try
            {
                doc.DeleteSheet(index);
                _views.RemoveAt(index);
                w.MarkDirty();
                RefreshAllText();
                RebuildTabs();
                ShowSheet(Math.Min(index, doc.Sheets.Count - 1));
            }
            catch (DocException ex) { MessageBox.Show(w, ex.Message, "LanChat"); }
        }

        /// <summary>Formula results on other sheets may change when a sheet goes away.</summary>
        private void RefreshAllText()
        {
            for (var s = 0; s < doc.Sheets.Count; s++)
            {
                var t = doc.Sheets[s].Table;
                for (var r = 0; r < Math.Min(t.Rows.Count, 2000); r++)
                    for (var c = 0; c < t.Columns.Count; c++)
                    {
                        if ((t.Rows[r][c] as string ?? "").Length == 0) continue;
                        var shown = doc.DisplayOf(s, r, c);
                        if (!Equals(t.Rows[r][c], shown)) t.Rows[r][c] = shown;
                    }
            }
        }

        // ───────────── grid ─────────────

        private const string CellStyleXaml = """
            <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="DataGridCell">
                <Setter Property="Foreground" Value="Black" />
                <Setter Property="BorderThickness" Value="0" />
                <Setter Property="BorderBrush" Value="Transparent" />
                <Setter Property="FocusVisualStyle" Value="{x:Null}" />
                <Setter Property="Template">
                    <Setter.Value>
                        <ControlTemplate TargetType="DataGridCell">
                            <Grid>
                                <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}">
                                    <ContentPresenter SnapsToDevicePixels="True" Margin="0,0,0,1" />
                                </Border>
                                <Border x:Name="sel" Background="#22217346" Visibility="Collapsed" IsHitTestVisible="False" />
                                <Border x:Name="cur" BorderBrush="#217346" BorderThickness="2" Visibility="Collapsed" IsHitTestVisible="False" Margin="-1" />
                            </Grid>
                            <ControlTemplate.Triggers>
                                <Trigger Property="IsSelected" Value="True">
                                    <Setter TargetName="sel" Property="Visibility" Value="Visible" />
                                </Trigger>
                                <Trigger Property="IsKeyboardFocusWithin" Value="True">
                                    <Setter TargetName="cur" Property="Visibility" Value="Visible" />
                                </Trigger>
                            </ControlTemplate.Triggers>
                        </ControlTemplate>
                    </Setter.Value>
                </Setter>
                <Style.Triggers>
                    <Trigger Property="IsSelected" Value="True">
                        <Setter Property="Background" Value="Transparent" />
                        <Setter Property="Foreground" Value="Black" />
                    </Trigger>
                </Style.Triggers>
            </Style>
            """;

        private static readonly Style BaseCellStyle = (Style)XamlReader.Parse(CellStyleXaml);

        private SheetView CreateView(int index)
        {
            var sheet = doc.Sheets[index];
            var version = new Version();
            var converter = new FormatConverter(doc, () => index < doc.Sheets.Count && ReferenceEquals(doc.Sheets[index], sheet) ? index : doc.Sheets.ToList().IndexOf(sheet));
            var grid = new DataGrid
            {
                ItemsSource = sheet.Table.DefaultView, AutoGenerateColumns = true, CanUserAddRows = false, CanUserDeleteRows = false,
                CanUserSortColumns = false, CanUserReorderColumns = false, SelectionUnit = DataGridSelectionUnit.CellOrRowHeader,
                SelectionMode = DataGridSelectionMode.Extended, EnableColumnVirtualization = true, EnableRowVirtualization = true,
                HeadersVisibility = DataGridHeadersVisibility.All, RowHeaderWidth = 46, GridLinesVisibility = _gridlines ? DataGridGridLinesVisibility.All : DataGridGridLinesVisibility.None,
                HorizontalGridLinesBrush = Brush("#E1E4E7"), VerticalGridLinesBrush = Brush("#E1E4E7"), ColumnWidth = new DataGridLength(doc.DefaultColumnPixels),
                MinColumnWidth = 12, FontFamily = new FontFamily(doc.DefaultFont + ", Segoe UI"), FontSize = doc.DefaultSize * 96 / 72, IsReadOnly = _readOnly,
                Background = Brushes.White, Foreground = Brushes.Black, BorderThickness = new Thickness(0), MinRowHeight = 4,
                ClipboardCopyMode = DataGridClipboardCopyMode.None, CellStyle = BaseCellStyle, LayoutTransform = _scale, FrozenColumnCount = _freeze ? 1 : 0,
                RowBackground = Brushes.White, AlternatingRowBackground = Brushes.White, ContextMenu = new ContextMenu(),
            };
            AutomationName(grid, "Sheet " + sheet.Name);
            VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
            var view = new SheetView { Grid = grid, Version = version, Tab = (ToggleButton)_tabStrip.Children[index] };

            grid.LoadingRow += (_, e) =>
            {
                var r = e.Row.GetIndex();
                e.Row.Header = (r + 1).ToString(CultureInfo.CurrentCulture);
                var si = doc.Sheets.ToList().IndexOf(sheet);
                if (si < 0) return;
                SizeRow(e.Row, si, r);
            };
            grid.AutoGeneratingColumn += (_, e) =>
            {
                var t = doc.Sheets.FirstOrDefault(x => ReferenceEquals(x, sheet))?.Table ?? sheet.Table;
                var col = t.Columns.IndexOf(e.PropertyName);
                e.Column.Header = e.PropertyName;
                if (col >= 0 && col < sheet.ColumnWidths.Length) e.Column.Width = new DataGridLength(sheet.ColumnWidths[col]);
                MultiBinding Fmt() => new()
                {
                    Converter = converter, ConverterParameter = col,
                    Bindings = { new Binding(), new Binding(nameof(Version.Value)) { Source = version } },
                };
                var cellStyle = new Style(typeof(DataGridCell), BaseCellStyle);
                cellStyle.Setters.Add(new Setter(SheetFmt.FormatProperty, Fmt()));
                e.Column.CellStyle = cellStyle;
                if (e.Column is DataGridTextColumn tc)
                {
                    var style = new Style(typeof(TextBlock));
                    // 2 + 2 px of padding and the 1 px gridline: Excel's 5 px, so a column fits what it fits in Excel.
                    style.Setters.Add(new Setter(TextBlock.PaddingProperty, new Thickness(2, 0, 2, 0)));
                    style.Setters.Add(new Setter(SheetFmt.FormatProperty, Fmt()));
                    tc.ElementStyle = style;
                }
                // A column resized by the user keeps its width in the saved workbook.
                var desc = DependencyPropertyDescriptor.FromProperty(DataGridColumn.WidthProperty, typeof(DataGridColumn));
                var column = e.Column;
                desc.AddValueChanged(column, (_, _) =>
                {
                    var si = doc.Sheets.ToList().IndexOf(sheet);
                    if (si < 0 || _readOnly || doc.IsCsv || !column.Width.IsAbsolute) return;
                    if (col >= 0 && col < sheet.ColumnWidths.Length && Math.Abs(sheet.ColumnWidths[col] - column.Width.DisplayValue) > 0.5)
                    {
                        doc.SetColumnWidth(si, col, column.Width.DisplayValue);
                        w.MarkDirty();
                        version.Bump();
                    }
                });
            };
            grid.CurrentCellChanged += (_, _) =>
            {
                if (!ReferenceEquals(Grid, grid) || Pos(grid.CurrentCell) is not var (r, c)) return;
                _current = (r, c);
                _cellRef.Text = SheetDoc.ColumnName(c) + (r + 1);
                _formula.Text = doc.GetInput(_sheet, r, c);
                UpdateState();
            };
            grid.SelectedCellsChanged += (_, _) =>
            {
                if (ReferenceEquals(Grid, grid) && SelectionRange() is { IsSingle: false } sel) _cellRef.Text = $"{sel.Rows}R × {sel.Cols}C";
            };
            // Like Excel, a single click only selects; double-click, F2 or typing edits.
            grid.BeginningEdit += (_, e) => { if (e.EditingEventArgs is MouseButtonEventArgs { ClickCount: < 2 }) e.Cancel = true; };
            grid.PreparingCellForEdit += (_, e) =>
            {
                if (e.EditingElement is TextBox box && Pos(new DataGridCellInfo(e.Row.Item, e.Column)) is var (r, c))
                {
                    // A cell entered by typing keeps the typed character; double-click / F2 shows the formula.
                    if (box.Text == (Sheet.Table.Rows[r][c] as string ?? "")) { box.Text = doc.GetInput(_sheet, r, c); box.CaretIndex = box.Text.Length; }
                    box.FontFamily = new FontFamily("Consolas, Segoe UI");
                }
            };
            grid.CellEditEnding += (_, e) =>
            {
                if (e.EditAction != DataGridEditAction.Commit || e.EditingElement is not TextBox box) return;
                if (Pos(new DataGridCellInfo(e.Row.Item, e.Column)) is not var (r, c)) return;
                var text = box.Text;
                var s = _sheet;
                // Let the grid finish committing, then show the computed value instead of the typed formula.
                w.Dispatcher.BeginInvoke(() =>
                {
                    if (s != _sheet) return;
                    Set(r, c, text);
                    if (r < Sheet.Table.Rows.Count && c < Sheet.Table.Columns.Count) Sheet.Table.Rows[r][c] = doc.DisplayOf(s, r, c);
                    if (_current is var (cr, cc) && cr == r && cc == c) _formula.Text = doc.GetInput(s, r, c);
                }, System.Windows.Threading.DispatcherPriority.Background);
            };
            grid.PreviewKeyDown += (_, e) => OnGridKey(grid, e);
            grid.PreviewMouseRightButtonDown += (_, e) =>
            {
                // Right-click selects the cell under the mouse unless it is already part of the selection.
                if (FindParent<DataGridCell>(e.OriginalSource as DependencyObject) is not { } cell) return;
                if (cell.IsSelected) return;
                grid.SelectedCells.Clear();
                var info = new DataGridCellInfo(cell);
                grid.CurrentCell = info;
                grid.SelectedCells.Add(info);
            };
            grid.ContextMenuOpening += (_, e) =>
            {
                if (FindParent<DataGridColumnHeader>(e.OriginalSource as DependencyObject) is not null && FindParent<DataGridCell>(e.OriginalSource as DependencyObject) is null) { }
                FillCellMenu(grid.ContextMenu!);
            };
            return view;
        }

        private (int Row, int Col)? Pos(DataGridCellInfo info) =>
            info.Column is null || info.Item is not DataRowView row ? null : (Sheet.Table.Rows.IndexOf(row.Row), info.Column.DisplayIndex);

        /// <summary>The selected block of cells (bounding box), or the current cell.</summary>
        private CellRange? SelectionRange()
        {
            var g = Grid;
            if (g is null) return null;
            if (g.SelectedCells.Count == 0) return _current is var (r, c) ? CellRange.Cell(r, c) : null;
            int r1 = int.MaxValue, c1 = int.MaxValue, r2 = -1, c2 = -1;
            foreach (var info in g.SelectedCells)
            {
                if (Pos(info) is not var (r, c) || r < 0) continue;
                r1 = Math.Min(r1, r); r2 = Math.Max(r2, r);
                c1 = Math.Min(c1, c); c2 = Math.Max(c2, c);
            }
            return r2 < 0 ? null : new CellRange(r1, c1, r2, c2);
        }

        private void SelectCell(int r, int c, int r2 = -1, int c2 = -1)
        {
            var g = Grid;
            var t = Sheet.Table;
            if (g is null || t.Rows.Count == 0 || g.Columns.Count == 0) return;
            r = Math.Clamp(r, 0, t.Rows.Count - 1);
            c = Math.Clamp(c, 0, g.Columns.Count - 1);
            var item = t.DefaultView[r];
            var col = g.Columns.First(x => x.DisplayIndex == c);
            g.SelectedCells.Clear();
            g.CurrentCell = new DataGridCellInfo(item, col);
            if (r2 >= r && c2 >= c)
            {
                for (var i = r; i <= Math.Min(r2, t.Rows.Count - 1); i++)
                    foreach (var cc in g.Columns.Where(x => x.DisplayIndex >= c && x.DisplayIndex <= c2))
                        g.SelectedCells.Add(new DataGridCellInfo(t.DefaultView[i], cc));
            }
            else g.SelectedCells.Add(g.CurrentCell);
            g.ScrollIntoView(item, col);
            if (!w._findBar?.IsKeyboardFocusWithin ?? true)
            {
                g.Focus();
                w.Dispatcher.BeginInvoke(() =>
                {
                    if (g.ItemContainerGenerator.ContainerFromItem(item) is DataGridRow row && col.GetCellContent(row)?.Parent is DataGridCell cell) cell.Focus();
                }, System.Windows.Threading.DispatcherPriority.Background);
            }
            _current = (r, c);
            _cellRef.Text = SheetDoc.ColumnName(c) + (r + 1);
            _formula.Text = doc.GetInput(_sheet, r, c);
            UpdateState();
        }

        /// <summary>After a structural change (new DataTable): re-bind the grid and restore the selection.</summary>
        private void Rebind(CellRange? select = null)
        {
            if (_views[_sheet] is not { } v) return;
            var keep = select ?? (_current is var (r, c) ? CellRange.Cell(r, c) : (CellRange?)null);
            v.Grid.ItemsSource = null;
            v.Grid.Columns.Clear();
            v.Grid.ItemsSource = Sheet.Table.DefaultView;
            v.Version.Bump();
            if (keep is { } k) w.Dispatcher.BeginInvoke(() => SelectCell(k.Row1, k.Col1, k.Row2, k.Col2), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void Apply(IReadOnlyList<(int Sheet, int Row, int Col, string Display)> changes)
        {
            foreach (var (s, r, c, text) in changes)
            {
                var t = doc.Sheets[s].Table;
                if (r < t.Rows.Count && c < t.Columns.Count) t.Rows[r][c] = text;
            }
            if (changes.Count > 0)
            {
                w.MarkDirty();
                foreach (var s in changes.Select(x => x.Sheet).Distinct())
                    if (s < _views.Count) _views[s]?.Version.Bump();
            }
        }

        private bool Guard(Action a)
        {
            try { a(); return true; }
            catch (DocException ex) { MessageBox.Show(w, ex.Message, "LanChat"); return false; }
            catch (InvalidOperationException ex) { MessageBox.Show(w, ex.Message, "LanChat"); return false; }
        }

        private bool Set(int r, int c, string text) => Guard(() => Apply(doc.SetCell(_sheet, r, c, text)));

        private void FormatSelection(FormatChange change)
        {
            if (_readOnly || SelectionRange() is not { } range) return;
            if (doc.IsCsv) { w.Status("CSV keeps values only — save as Excel (.xlsx) in Excel to keep formatting."); return; }
            if (!Guard(() => Apply(doc.Format(_sheet, range, change)))) return;
            w.MarkDirty();
            _views[_sheet]?.Version.Bump();
            if (change.Size is not null || change.Wrap is not null) RefreshRowHeights(range);
            UpdateState();
        }

        /// <summary>
        /// Every row gets its height explicitly (the grid has no fixed RowHeight: that would pin each cell to it, so a taller
        /// row's cells, fills and text would be cut off). Rows with wrapped text size to their content.
        /// </summary>
        private void SizeRow(DataGridRow row, int sheet, int r) =>
            row.Height = doc.WrapsText(sheet, r) ? double.NaN : doc.RowHeight(sheet, r);

        private void RefreshRowHeights(CellRange range)
        {
            if (Grid is not { } g) return;
            for (var r = range.Row1; r <= range.Row2; r++)
            {
                if (g.ItemContainerGenerator.ContainerFromIndex(r) is not DataGridRow row) continue;
                SizeRow(row, _sheet, r);
            }
        }

        private void OnGridKey(DataGrid grid, KeyEventArgs e)
        {
            var editing = Keyboard.FocusedElement is TextBox;
            if (editing) return;
            var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
            if (e.Key == Key.Delete && !_readOnly) { ClearSelection(ClearKind.Contents); e.Handled = true; }
            else if (ctrl && e.Key == Key.C) { Copy(); e.Handled = true; }
            else if (ctrl && e.Key == Key.X && !_readOnly) { Cut(); e.Handled = true; }
            else if (ctrl && e.Key == Key.V && !_readOnly) { Paste(); e.Handled = true; }
            else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.V && !_readOnly) { Paste(valuesOnly: true); e.Handled = true; }
            else if (ctrl && e.Key == Key.B && !_readOnly) { FormatSelection(new FormatChange { Bold = _bold?.IsChecked != true }); e.Handled = true; }
            else if (ctrl && e.Key == Key.I && !_readOnly) { FormatSelection(new FormatChange { Italic = _italic?.IsChecked != true }); e.Handled = true; }
            else if (ctrl && e.Key == Key.U && !_readOnly) { FormatSelection(new FormatChange { Underline = _under?.IsChecked != true }); e.Handled = true; }
        }

        // ───────────── clipboard ─────────────

        /// <summary>
        /// The last block copied in any workbook window, with its formulas and formats; a paste uses it while the
        /// system clipboard still holds its text (otherwise the clipboard's text is pasted, e.g. from Excel or a browser).
        /// </summary>
        private static SheetClip? s_clip;

        private void Copy() => CopyRange(cut: false);

        /// <summary>Cut = copy, then clear; pasting moves the block (formulas keep their references).</summary>
        private void Cut()
        {
            if (CopyRange(cut: true)) ClearSelection(ClearKind.Contents);
        }

        private bool CopyRange(bool cut)
        {
            if (SelectionRange() is not { } range) return false;
            try
            {
                s_clip?.Dispose();
                s_clip = doc.CopyClip(_sheet, range, cut);
                Clipboard.SetText(s_clip?.Text ?? doc.CopyText(_sheet, range));
                w.Status($"{(cut ? "Cut" : "Copied")} {range.Normalized.Address} — select where to paste and press Ctrl+V");
                return true;
            }
            catch (Exception ex) { w.Status("Could not copy: " + ex.Message); return false; }
        }

        private void Paste() => Paste(valuesOnly: false);

        /// <summary>
        /// Pastes into the selection like Excel: a block copied here brings its formulas (references shifted) and
        /// formats, and fills a selection that is a whole number of blocks; other text pastes as values.
        /// </summary>
        private void Paste(bool valuesOnly)
        {
            if (_readOnly || _current is not var (r, c)) return;
            string text;
            try { if (!Clipboard.ContainsText()) return; text = Clipboard.GetText(); }
            catch (Exception ex) { w.Status("Could not read the clipboard: " + ex.Message); return; }
            var target = (SelectionRange() ?? CellRange.Cell(r, c)).Normalized;
            var cols = Sheet.Table.Columns.Count;
            CellRange filled;
            if (!valuesOnly && s_clip is { } clip && !doc.IsCsv && clip.Text == text)
            {
                var result = default((IReadOnlyList<(int Sheet, int Row, int Col, string Display)> Changes, CellRange Filled));
                if (!Guard(() => { result = doc.PasteClip(_sheet, target, clip); Apply(result.Changes); })) return;
                filled = result.Filled;
                if (clip.Cut) { s_clip = null; clip.Dispose(); } // a cut block is moved once
                RefreshRowHeights(filled);
            }
            else
            {
                var values = SheetDoc.ParseClipboard(text);
                if (values.Count == 0) return;
                // One value pasted into several selected cells fills them all.
                if (values.Count == 1 && values[0].Count == 1 && !target.IsSingle)
                    values = [.. Enumerable.Range(0, target.Rows).Select(_ => (IReadOnlyList<string>)Enumerable.Repeat(values[0][0], target.Cols).ToList())];
                if (!Guard(() => Apply(doc.SetCells(_sheet, target.Row1, target.Col1, values)))) return;
                filled = new CellRange(target.Row1, target.Col1, target.Row1 + values.Count - 1, target.Col1 + values.Max(x => x.Count) - 1);
            }
            if (Sheet.Table.Columns.Count != cols) Rebind(filled);
            else SelectCell(filled.Row1, filled.Col1, filled.Row2, filled.Col2);
            w.Status(filled.IsSingle ? $"Pasted into {filled.Address}" : $"Pasted {filled.Rows} × {filled.Cols} cells into {filled.Address}");
        }

        private void ClearSelection(ClearKind kind)
        {
            if (_readOnly || SelectionRange() is not { } range) return;
            if (kind != ClearKind.Contents && doc.IsCsv) kind = ClearKind.Contents;
            if (!Guard(() => Apply(doc.Clear(_sheet, range, kind)))) return;
            if (kind != ClearKind.Contents) { w.MarkDirty(); _views[_sheet]?.Version.Bump(); RefreshRowHeights(range); }
            if (_current is var (r, c)) _formula.Text = doc.GetInput(_sheet, r, c);
            UpdateState();
        }

        // ───────────── structure ─────────────

        private void Structure(Action change, CellRange? select = null)
        {
            if (_readOnly) return;
            if (!Guard(change)) return;
            w.MarkDirty();
            Rebind(select);
        }

        private void InsertRows(bool below)
        {
            if (SelectionRange() is not { } s) return;
            var at = below ? s.Row2 + 1 : s.Row1;
            Structure(() => doc.InsertRows(_sheet, at, s.Rows), new CellRange(at, s.Col1, at + s.Rows - 1, s.Col1));
        }

        private void InsertColumns(bool right)
        {
            if (SelectionRange() is not { } s) return;
            var at = right ? s.Col2 + 1 : s.Col1;
            Structure(() => doc.InsertColumns(_sheet, at, s.Cols), new CellRange(s.Row1, at, s.Row1, at + s.Cols - 1));
        }

        private void DeleteRows()
        {
            if (SelectionRange() is not { } s) return;
            Structure(() => doc.DeleteRows(_sheet, s.Row1, s.Rows), CellRange.Cell(s.Row1, s.Col1));
        }

        private void DeleteColumns()
        {
            if (SelectionRange() is not { } s) return;
            Structure(() => doc.DeleteColumns(_sheet, s.Col1, s.Cols), CellRange.Cell(s.Row1, s.Col1));
        }

        private void Sort(bool descending)
        {
            if (SelectionRange() is not { } s || _current is not var (_, key)) return;
            CellRange sorted = default;
            Structure(() => sorted = doc.Sort(_sheet, s, key, descending));
            if (sorted.Rows > 0) w.Status($"Sorted {sorted.Address} by column {SheetDoc.ColumnName(key)} {(descending ? "Z → A" : "A → Z")}");
        }

        private void InsertFunction(string f)
        {
            if (_readOnly || SelectionRange() is not { } s) return;
            if (f is "IF")
            {
                if (_current is not var (r0, c0)) return;
                _formula.Text = "=IF(";
                _formula.Focus();
                _formula.CaretIndex = _formula.Text.Length;
                w.Status($"Type the condition, the value if true and the value if false, e.g. =IF(A1>10, \"High\", \"Low\") — Enter puts it in {SheetDoc.ColumnName(c0)}{r0 + 1}");
                return;
            }
            if (f is "TODAY")
            {
                if (_current is var (r1, c1) && Set(r1, c1, "=TODAY()")) SelectCell(r1, c1);
                return;
            }
            var (row, col, formula) = doc.SuggestFunction(_sheet, s, f);
            var rows = Sheet.Table.Rows.Count;
            var cols = Sheet.Table.Columns.Count;
            if (Set(row, col, formula))
            {
                if (Sheet.Table.Rows.Count != rows || Sheet.Table.Columns.Count != cols) Rebind(CellRange.Cell(row, col));
                else SelectCell(row, col);
                w.Status($"{SheetDoc.ColumnName(col)}{row + 1}: {formula}");
            }
        }

        // ───────────── find & replace ─────────────

        public bool Find(string text, bool matchCase, bool backwards)
        {
            var (r, c) = _current ?? (backwards ? (0, 0) : (-1, Sheet.Table.Columns.Count - 1));
            if (doc.Find(_sheet, text, r, c, matchCase, false, backwards) is not var (fr, fc)) return false;
            SelectCell(fr, fc);
            return true;
        }

        public bool ReplaceOne(string find, string replacement, bool matchCase)
        {
            if (_current is not var (r, c)) return false;
            var changes = Array.Empty<(int, int, int, string)>() as IReadOnlyList<(int Sheet, int Row, int Col, string Display)>;
            if (!Guard(() => changes = doc.Replace(_sheet, r, c, find, replacement, matchCase))) return false;
            Apply(changes);
            if (changes.Count > 0) _formula.Text = doc.GetInput(_sheet, r, c);
            return changes.Count > 0;
        }

        public int ReplaceAll(string find, string replacement, bool matchCase)
        {
            var count = 0;
            Guard(() =>
            {
                var (n, changes) = doc.ReplaceAll(_sheet, find, replacement, matchCase);
                count = n;
                Apply(changes);
            });
            if (_current is var (r, c)) _formula.Text = doc.GetInput(_sheet, r, c);
            return count;
        }

        public void Zoom(double z)
        {
            _scale.ScaleX = z;
            _scale.ScaleY = z;
        }

        // ───────────── ribbon ─────────────

        private T Fmt<T>(T control) where T : FrameworkElement
        {
            _formatControls.Add(control);
            return control;
        }

        private static Path AlignIcon(string data)
        {
            var p = new Path { Data = Geometry.Parse(data), StrokeThickness = 1.4, Width = 16, Height = 16, Stretch = Stretch.None, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            p.SetResourceReference(Shape.StrokeProperty, "B.Text");
            return p;
        }

        public void BuildRibbon()
        {
            var editable = !_readOnly;
            // ── Home ──
            var home = w.AddTab("Home");
            var clip = w.AddGroup(home, "Clipboard");
            clip.Children.Add(Big("", "Paste", "Paste (Ctrl+V) — tab-separated text from Excel or Sheets fills several cells", Paste));
            clip.Children.Add(Col(
                Small("", "Cut", "Cut (Ctrl+X): copies and clears the cells", Cut),
                Small("", "Copy", "Copy (Ctrl+C)", Copy)));

            var font = w.AddGroup(home, "Font");
            _fonts = Combo(130, "Font", WordFonts);
            _sizes = Combo(50, "Font size", FontSizes);
            void ApplyFont() { if (!_updating && !string.IsNullOrWhiteSpace(_fonts.Text)) FormatSelection(new FormatChange { Font = _fonts.Text.Trim() }); }
            void ApplySize() { if (!_updating && double.TryParse(_sizes.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var pt) && pt is >= 1 and <= 409) FormatSelection(new FormatChange { Size = pt }); }
            _fonts.SelectionChanged += (_, _) => { if (!_updating && _fonts.IsDropDownOpen | _fonts.IsKeyboardFocusWithin) w.Dispatcher.BeginInvoke(ApplyFont); };
            _fonts.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyFont(); };
            _sizes.SelectionChanged += (_, _) => { if (!_updating && _sizes.IsDropDownOpen | _sizes.IsKeyboardFocusWithin) w.Dispatcher.BeginInvoke(ApplySize); };
            _sizes.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplySize(); };
            double CurrentSize() => _current is var (r, c) && doc.GetFormat(_sheet, r, c).Size is > 0 and var s ? s : doc.DefaultSize;
            _bold = Toggle(Letter("B", t => t.FontWeight = FontWeights.Bold), null, "Bold (Ctrl+B)", on => FormatSelection(new FormatChange { Bold = on }));
            _italic = Toggle(Letter("I", t => { t.FontStyle = FontStyles.Italic; t.FontFamily = new FontFamily("Georgia"); }), null, "Italic (Ctrl+I)", on => FormatSelection(new FormatChange { Italic = on }));
            _under = Toggle(Letter("U", t => t.TextDecorations = TextDecorations.Underline), null, "Underline (Ctrl+U)", on => FormatSelection(new FormatChange { Underline = on }));
            _strike = Toggle(Letter("ab", t => t.TextDecorations = TextDecorations.Strikethrough), null, "Strikethrough", on => FormatSelection(new FormatChange { Strike = on }));
            var borders = DropButton("", null, "Borders", () =>
            [
                Mi("All borders", "", () => FormatSelection(new FormatChange { Border = BorderPreset.All })),
                Mi("Outside borders", null, () => FormatSelection(new FormatChange { Border = BorderPreset.Outside })),
                Mi("Thick outside border", null, () => FormatSelection(new FormatChange { Border = BorderPreset.Thick })),
                new Separator(),
                Mi("Top border", null, () => FormatSelection(new FormatChange { Border = BorderPreset.Top })),
                Mi("Bottom border", null, () => FormatSelection(new FormatChange { Border = BorderPreset.Bottom })),
                Mi("Left border", null, () => FormatSelection(new FormatChange { Border = BorderPreset.Left })),
                Mi("Right border", null, () => FormatSelection(new FormatChange { Border = BorderPreset.Right })),
                new Separator(),
                Mi("No border", "", () => FormatSelection(new FormatChange { Border = BorderPreset.None })),
            ]);
            var fill = ColorPicker(Glyph("", 14), "Fill colour", "FFFF00", hex => FormatSelection(new FormatChange { Fill = hex }), "No fill");
            var color = ColorPicker(Letter("A", t => { t.FontWeight = FontWeights.SemiBold; t.FontSize = 13; }), "Font colour", "C00000", hex => FormatSelection(new FormatChange { Color = hex }), "Automatic");
            font.Children.Add(Fmt(Col(
                Row(_fonts, _sizes,
                    Small("", null, "Increase font size", () => FormatSelection(new FormatChange { Size = NextSize(CurrentSize(), +1) })),
                    Small("", null, "Decrease font size", () => FormatSelection(new FormatChange { Size = NextSize(CurrentSize(), -1) }))),
                new Border { Height = 4 },
                Row(_bold, _italic, _under, _strike, borders, fill, color))));

            var align = w.AddGroup(home, "Alignment");
            _v[VAlign.Top] = Toggle(AlignIcon("M2,2.5 H14 M8,5 V14 M5,8 L8,5 L11,8"), null, "Top align", _ => FormatSelection(new FormatChange { VAlign = VAlign.Top }));
            _v[VAlign.Center] = Toggle(AlignIcon("M2,8 H14 M8,1 V5 M6,3 L8,5 L10,3 M8,15 V11 M6,13 L8,11 L10,13"), null, "Middle align", _ => FormatSelection(new FormatChange { VAlign = VAlign.Center }));
            _v[VAlign.Bottom] = Toggle(AlignIcon("M2,13.5 H14 M8,2 V11 M5,8 L8,11 L11,8"), null, "Bottom align", _ => FormatSelection(new FormatChange { VAlign = VAlign.Bottom }));
            _h[HAlign.Left] = Toggle("", null, "Align left", on => FormatSelection(new FormatChange { HAlign = on ? HAlign.Left : HAlign.General }));
            _h[HAlign.Center] = Toggle("", null, "Centre", on => FormatSelection(new FormatChange { HAlign = on ? HAlign.Center : HAlign.General }));
            _h[HAlign.Right] = Toggle("", null, "Align right", on => FormatSelection(new FormatChange { HAlign = on ? HAlign.Right : HAlign.General }));
            _wrap = Toggle("", "Wrap text", "Show long text on several lines", on => FormatSelection(new FormatChange { Wrap = on }));
            var merge = Small("", "Merge & centre", "Merge the selected cells into one and centre it (again to unmerge)", () =>
            {
                if (_readOnly || SelectionRange() is not { } range) return;
                if (doc.IsCsv) { w.Status("CSV keeps values only — merged cells can't be saved."); return; }
                if (!range.IsSingle && MessageBox.Show(w, "Merging keeps only the top-left value. Merge the cells?", "Merge & centre", MessageBoxButton.OKCancel) != MessageBoxResult.OK
                    && doc.MergeAt(_sheet, range.Row1, range.Col1) is null) return;
                if (!Guard(() => Apply(doc.MergeOrUnmerge(_sheet, range)))) return;
                w.MarkDirty();
                _views[_sheet]?.Version.Bump();
                w.Status(doc.MergeAt(_sheet, range.Row1, range.Col1) is { } m ? $"Merged {m.Address} (shown merged when printed and in Excel)" : $"Unmerged {range.Address}");
            });
            align.Children.Add(Fmt(Col(Row(_v[VAlign.Top], _v[VAlign.Center], _v[VAlign.Bottom]), new Border { Height = 4 }, Row(_h[HAlign.Left], _h[HAlign.Center], _h[HAlign.Right]))));
            align.Children.Add(Fmt(Col(_wrap, merge)));

            var number = w.AddGroup(home, "Number");
            _numbers = Combo(118, "Number format", ["General", "Number", "Currency", "Percentage", "Date", "Text"], editable: false);
            _numbers.SelectionChanged += (_, _) =>
            {
                if (_updating || _numbers.SelectedIndex < 0) return;
                FormatSelection(new FormatChange { Number = (NumberKind)_numbers.SelectedIndex });
            };
            var symbol = CultureInfo.CurrentCulture.NumberFormat.CurrencySymbol;
            number.Children.Add(Fmt(Col(_numbers, new Border { Height = 4 },
                Row(
                    Small(Letter(symbol), null, "Currency format", () => FormatSelection(new FormatChange { Number = NumberKind.Currency })),
                    Small(Letter("%"), null, "Percent style", () => FormatSelection(new FormatChange { Number = NumberKind.Percent })),
                    Small(Letter(",", t => t.FontWeight = FontWeights.Bold), null, "Thousands separator (Number format)", () => FormatSelection(new FormatChange { Number = NumberKind.Number })),
                    Small(Letter(".00", t => t.FontSize = 11), null, "Increase decimal", () => FormatSelection(new FormatChange { Decimals = +1 })),
                    Small(Letter(".0", t => t.FontSize = 11), null, "Decrease decimal", () => FormatSelection(new FormatChange { Decimals = -1 }))))));

            var cells = w.AddGroup(home, "Cells");
            cells.Children.Add(DropButton("", "Insert", "Insert cells, rows, columns or a sheet", InsertItems, big: true));
            cells.Children.Add(DropButton("", "Delete", "Delete rows, columns or a sheet", DeleteItems, big: true));

            var editing = w.AddGroup(home, "Editing");
            editing.Children.Add(Col(
                DropButton(Letter("Σ", t => t.FontWeight = FontWeights.SemiBold), "AutoSum", "Sum the numbers above or to the left", () =>
                    new[] { "SUM", "AVERAGE", "COUNT", "MAX", "MIN" }.Select(f => (object)Mi(f switch
                    {
                        "SUM" => "Sum", "AVERAGE" => "Average", "COUNT" => "Count numbers", "MAX" => "Max", _ => "Min",
                    }, null, () => InsertFunction(f)))),
                DropButton("", "Clear", "Clear contents or formats", () =>
                [
                    Mi("Clear all", null, () => ClearSelection(ClearKind.All), enabled: !doc.IsCsv),
                    Mi("Clear formats", null, () => ClearSelection(ClearKind.Formats), enabled: !doc.IsCsv),
                    Mi("Clear contents", null, () => ClearSelection(ClearKind.Contents), "Delete"),
                ]),
                DropButton("", "Sort", "Sort the data around the selected cell", SortItems)));
            editing.Children.Add(Big("", "Find & select", "Find and replace (Ctrl+F / Ctrl+H)", () => w.ShowFind(false)));

            // ── Insert ──
            var insert = w.AddTab("Insert");
            var ins = w.AddGroup(insert, "Cells");
            ins.Children.Add(Big("", "Rows above", "Insert rows above the selection", () => InsertRows(false)));
            ins.Children.Add(Big("", "Columns left", "Insert columns to the left of the selection", () => InsertColumns(false)));
            ins.Children.Add(Big("", "New sheet", "Add a sheet", () => AddSheet()));
            var funcs = w.AddGroup(insert, "Functions");
            Button F(string name, string tip) => Small(Letter("fx", t => { t.FontStyle = FontStyles.Italic; t.FontSize = 12; }), name, tip, () => InsertFunction(name));
            funcs.Children.Add(Col(F("SUM", "Add up numbers"), F("AVERAGE", "Average of numbers"), F("COUNT", "Count cells with numbers")));
            funcs.Children.Add(Col(F("MIN", "Smallest number"), F("MAX", "Largest number"), F("IF", "Choose a value by a condition")));
            funcs.Children.Add(Col(F("TODAY", "Today's date (updates every day)")));

            // ── Data ──
            var data = w.AddTab("Data");
            var sort = w.AddGroup(data, "Sort");
            sort.Children.Add(Big("", "A → Z", "Sort smallest to largest by the selected column", () => Sort(false)));
            sort.Children.Add(Big("", "Z → A", "Sort largest to smallest by the selected column", () => Sort(true)));
            var tools = w.AddGroup(data, "Tools");
            tools.Children.Add(Big("", "Find", "Find (Ctrl+F)", () => w.ShowFind(false)));
            tools.Children.Add(Big("", "Replace", "Replace (Ctrl+H)", () => w.ShowFind(true)));

            // ── View ──
            var view = w.AddTab("View");
            var show = w.AddGroup(view, "Show");
            var grid = Toggle("", "Gridlines", "Show the cell grid", on =>
            {
                _gridlines = on;
                foreach (var v in _views) if (v is not null) v.Grid.GridLinesVisibility = on ? DataGridGridLinesVisibility.All : DataGridGridLinesVisibility.None;
            });
            grid.IsChecked = true;
            var freeze = Toggle("", "Freeze first column", "Keep the first column visible while scrolling", on =>
            {
                _freeze = on;
                foreach (var v in _views) if (v is not null) v.Grid.FrozenColumnCount = on ? 1 : 0;
            });
            show.Children.Add(Col(grid, freeze));
            var zoom = w.AddGroup(view, "Zoom");
            zoom.Children.Add(Big("", "100%", "Zoom to 100%", () => w.Zoom(1)));
            zoom.Children.Add(Col(
                Small("", "Zoom in", "Zoom in (Ctrl +)", () => w.Zoom(w._zoom * 1.2)),
                Small("", "Zoom out", "Zoom out (Ctrl −)", () => w.Zoom(w._zoom / 1.2))));
            var print = w.AddGroup(view, "Print");
            print.Children.Add(Big("", "Print", "Print (Ctrl+P)", w.ShowPrint));

            if (_readOnly)
            {
                foreach (var tab in new[] { home, insert, data })
                    foreach (var g in tab.Children.OfType<FrameworkElement>()) DisableGroup(g, doc.ReadOnlyReason!, exceptCopy: tab == home);
            }
            else if (doc.IsCsv)
            {
                foreach (var c in _formatControls) Disable(c, "CSV keeps values only — formatting can't be saved in a CSV file.");
            }
        }

        private static void Disable(FrameworkElement c, string why)
        {
            c.IsEnabled = false;
            c.ToolTip = why;
            ToolTipService.SetShowOnDisabled(c, true);
        }

        private void DisableGroup(FrameworkElement group, string why, bool exceptCopy)
        {
            // Read-only workbooks: everything except Copy / Find.
            if (exceptCopy && group is Border { Child: DockPanel d } && d.Children.OfType<TextBlock>().FirstOrDefault()?.Text is "Clipboard" or "Editing")
            {
                foreach (var b in FindAll<Button>(group))
                    if (b.ToolTip is string tip && !tip.StartsWith("Copy", StringComparison.Ordinal) && !tip.StartsWith("Find", StringComparison.Ordinal)) Disable(b, why);
                return;
            }
            Disable(group, why);
        }

        private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is T t) yield return t;
                foreach (var d in FindAll<T>(child)) yield return d;
            }
        }

        private static double NextSize(double pt, int dir)
        {
            double[] sizes = [6, 8, 9, 10, 11, 12, 14, 16, 18, 20, 24, 28, 36, 48, 72];
            return dir > 0 ? sizes.FirstOrDefault(s => s > pt + 0.1, pt + 4) : sizes.LastOrDefault(s => s < pt - 0.1, Math.Max(1, pt - 1));
        }

        private IEnumerable<object> InsertItems() =>
        [
            Mi("Insert rows above", "", () => InsertRows(false)),
            Mi("Insert rows below", "", () => InsertRows(true)),
            Mi("Insert columns left", "", () => InsertColumns(false)),
            Mi("Insert columns right", "", () => InsertColumns(true)),
            new Separator(),
            Mi("Insert sheet", "", () => AddSheet(), enabled: doc.CanManageSheets),
        ];

        private IEnumerable<object> DeleteItems() =>
        [
            Mi("Delete rows", "", DeleteRows),
            Mi("Delete columns", "", DeleteColumns),
            new Separator(),
            Mi("Delete sheet", "", () => DeleteSheet(_sheet), enabled: doc.CanManageSheets && doc.Sheets.Count > 1),
        ];

        private IEnumerable<object> SortItems() =>
        [
            Mi("Sort A → Z", "", () => Sort(false)),
            Mi("Sort Z → A", "", () => Sort(true)),
        ];

        private void FillCellMenu(ContextMenu m)
        {
            m.Items.Clear();
            var editable = !_readOnly;
            var formats = editable && !doc.IsCsv;
            m.Items.Add(Mi("Cut", "", Cut, "Ctrl+X", editable));
            m.Items.Add(Mi("Copy", "", Copy, "Ctrl+C"));
            var canPaste = editable && Clipboard.ContainsText();
            m.Items.Add(Mi("Paste", "", Paste, "Ctrl+V", canPaste));
            m.Items.Add(Mi("Paste values only", "", () => Paste(valuesOnly: true), "Ctrl+Shift+V", canPaste));
            m.Items.Add(new Separator());
            m.Items.Add(Sub("Insert", "", InsertItems().ToArray()));
            m.Items.Add(Sub("Delete", "", DeleteItems().ToArray()));
            m.Items.Add(Mi("Clear contents", "", () => ClearSelection(ClearKind.Contents), "Delete", editable));
            m.Items.Add(new Separator());
            m.Items.Add(Sub("Sort", "", SortItems().ToArray()));
            m.Items.Add(Mi("Insert AutoSum", null, () => InsertFunction("SUM"), enabled: editable));
            m.Items.Add(new Separator());
            var f = _current is var (r, c) ? doc.GetFormat(_sheet, r, c) : CellFormat.Default;
            m.Items.Add(Sub("Format", "",
                Mi("Bold", "", () => FormatSelection(new FormatChange { Bold = !f.Bold }), "Ctrl+B", formats, f.Bold),
                Mi("Italic", "", () => FormatSelection(new FormatChange { Italic = !f.Italic }), "Ctrl+I", formats, f.Italic),
                Mi("Underline", "", () => FormatSelection(new FormatChange { Underline = !f.Underline }), "Ctrl+U", formats, f.Underline),
                new Separator(),
                Mi("Wrap text", "", () => FormatSelection(new FormatChange { Wrap = !f.Wrap }), enabled: formats, isChecked: f.Wrap),
                Mi("All borders", "", () => FormatSelection(new FormatChange { Border = BorderPreset.All }), enabled: formats),
                Mi("Yellow fill", "", () => FormatSelection(new FormatChange { Fill = "FFFF00" }), enabled: formats),
                Mi("No fill", null, () => FormatSelection(new FormatChange { Fill = "" }), enabled: formats),
                new Separator(),
                Mi("Number", null, () => FormatSelection(new FormatChange { Number = NumberKind.Number }), enabled: formats),
                Mi("Currency", null, () => FormatSelection(new FormatChange { Number = NumberKind.Currency }), enabled: formats),
                Mi("Percentage", null, () => FormatSelection(new FormatChange { Number = NumberKind.Percent }), enabled: formats),
                Mi("Date", null, () => FormatSelection(new FormatChange { Number = NumberKind.Date }), enabled: formats),
                new Separator(),
                Mi("Clear formats", "", () => ClearSelection(ClearKind.Formats), enabled: formats)));
            m.Items.Add(Mi("Find…", "", () => w.ShowFind(false), "Ctrl+F"));
        }

        /// <summary>Ribbon toggles follow the current cell.</summary>
        private void UpdateState()
        {
            if (_bold is null || _current is not var (r, c)) return;
            _updating = true;
            try
            {
                var f = doc.GetFormat(_sheet, r, c);
                _bold.IsChecked = f.Bold;
                _italic!.IsChecked = f.Italic;
                _under!.IsChecked = f.Underline;
                _strike!.IsChecked = f.Strike;
                _wrap!.IsChecked = f.Wrap;
                foreach (var (a, b) in _h) b.IsChecked = f.HAlign == a;
                foreach (var (a, b) in _v) b.IsChecked = f.VAlign == a;
                _fonts!.Text = f.Font ?? doc.DefaultFont;
                _sizes!.Text = (f.Size > 0 ? f.Size : doc.DefaultSize).ToString(CultureInfo.CurrentCulture);
            }
            finally { _updating = false; }
        }
    }
}
