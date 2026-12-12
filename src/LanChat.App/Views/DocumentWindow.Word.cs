using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using LanChat.Docs;
using LanChat.Docs.Print;
using Microsoft.Win32;

namespace LanChat.App.Views;

/// <summary>Word (.docx): the page editor and its ribbon (Home / Insert / Layout / View).</summary>
public sealed partial class DocumentWindow
{
    private static readonly string[] WordFonts =
        ["Aptos", "Arial", "Calibri", "Calibri Light", "Cambria", "Candara", "Consolas", "Courier New", "Georgia", "Segoe UI", "Tahoma", "Times New Roman", "Trebuchet MS", "Verdana"];
    private static readonly string[] FontSizes = ["8", "9", "10", "10.5", "11", "12", "14", "16", "18", "20", "24", "28", "36", "48", "72"];

    private void ShowWord()
    {
        var doc = WordDoc.Load(_source);
        // A RichTextBox replaces the FlowDocument's PagePadding with its own, so the page margins go on the
        // page border and the editor only covers the text area.
        doc.Document.PagePadding = new Thickness(0);
        doc.Document.PageWidth = double.NaN;
        var rtb = new RichTextBox
        {
            Document = doc.Document, BorderThickness = new Thickness(0), AcceptsTab = true, IsInactiveSelectionHighlightEnabled = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, Background = Brushes.White, Foreground = Brushes.Black, Padding = new Thickness(0),
            SpellCheck = { IsEnabled = true }, IsDocumentEnabled = true, ContextMenu = new ContextMenu(),
        };
        AutomationName(rtb, "Document");
        var page = new Border
        {
            Background = Brushes.White, BorderBrush = Brush("#D1D7DB"), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(24), MinHeight = 600, Child = rtb, Cursor = Cursors.IBeam,
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 10, ShadowDepth = 1, Opacity = 0.12 },
        };
        void Layout()
        {
            page.Padding = doc.PageMargin;
            rtb.Width = Math.Max(200, doc.PageWidth - doc.PageMargin.Left - doc.PageMargin.Right);
            page.MinHeight = Math.Min(doc.Page.Height, 1400) * 0.75;
        }
        Layout();
        // Focusing the editor asks the scroller to show the whole editor, which hides the top page margin.
        // Only let caret/selection requests (which carry a rectangle) scroll the page.
        page.RequestBringIntoView += (_, e) =>
        {
            if (ReferenceEquals(e.TargetObject, rtb) && e.TargetRect.IsEmpty) e.Handled = true;
        };
        page.MouseLeftButtonDown += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, page)) return;
            rtb.Focus();
            rtb.CaretPosition = rtb.GetPositionFromPoint(e.GetPosition(rtb), true) ?? rtb.Document.ContentEnd;
            e.Handled = true;
        };
        var scale = new ScaleTransform(1, 1);
        page.LayoutTransform = scale;
        var scroller = new ScrollViewer
        {
            Content = page, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false,
        };
        scroller.SetResourceReference(BackgroundProperty, "B.Canvas");
        _body.Content = scroller;

        void Changed() => MarkDirty();
        var editor = new WordEditor(this, doc, rtb, Changed, Layout);
        editor.BuildRibbon(scale, scroller, page);
        rtb.ContextMenuOpening += (_, e) => editor.FillMenu(rtb.ContextMenu);
        Searchable(editor.Find, editor.ReplaceOne, editor.ReplaceAll);

        if (doc.ReadOnlyParts.Count > 0)
            Banner($"Shown read-only here: {string.Join("; ", doc.ReadOnlyParts)}. These parts are kept exactly as they are when you save. " +
                   "To change them, use “Open in Word”.");
        Editable(path => { doc.Save(_source, path); return Task.CompletedTask; });
        Printable(() => PrintJob.ForWord(doc, _host.FileName));
        Zoomable(z => { scale.ScaleX = z; scale.ScaleY = z; }, Math.Clamp((ActualWidth - 80) / (doc.PageWidth + 50), 0.4, 1.0));
        Dispatcher.BeginInvoke(() => rtb.TextChanged += (_, _) => MarkDirty(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Status("Edit the text directly. Ctrl+B / I / U for bold, italic, underline · Ctrl+F to find · Ctrl+P to print.");
        rtb.Focus();
    }

    /// <summary>The Word ribbon, its commands, find &amp; replace and the right-click menu.</summary>
    private sealed class WordEditor(DocumentWindow w, WordDoc doc, RichTextBox rtb, Action changed, Action relayout)
    {
        private bool _updating;
        private ComboBox? _fonts, _sizes;
        private ToggleButton? _bold, _italic, _under, _strike, _sub, _sup;
        private readonly Dictionary<TextAlignment, ToggleButton> _align = [];
        private readonly Dictionary<string, ToggleButton> _styles = [];

        private TextSelection Sel => rtb.Selection;

        private void Apply(DependencyProperty p, object? value)
        {
            Sel.ApplyPropertyValue(p, value);
            changed();
            rtb.Focus();
        }

        private void Exec(RoutedCommand cmd)
        {
            rtb.Focus();
            if (cmd.CanExecute(null, rtb)) cmd.Execute(null, rtb);
        }

        private IEnumerable<Paragraph> SelectedParagraphs() =>
            doc.Paragraphs().Where(p => p.ContentEnd.CompareTo(Sel.Start) >= 0 && p.ContentStart.CompareTo(Sel.End) <= 0).ToList();

        private bool Has(TextDecorationLocation where) =>
            Sel.GetPropertyValue(Inline.TextDecorationsProperty) is TextDecorationCollection d && d.Any(x => x.Location == where);

        private void ToggleDecoration(TextDecorationLocation where)
        {
            var current = Sel.GetPropertyValue(Inline.TextDecorationsProperty) as TextDecorationCollection;
            var list = current?.Where(x => x.Location != where).ToList() ?? [];
            if (current?.Any(x => x.Location == where) != true)
                list.AddRange(where == TextDecorationLocation.Underline ? TextDecorations.Underline : TextDecorations.Strikethrough);
            Apply(Inline.TextDecorationsProperty, new TextDecorationCollection(list));
        }

        public void BuildRibbon(ScaleTransform scale, ScrollViewer scroller, Border page)
        {
            // ── Home ──
            var home = w.AddTab("Home");
            var clip = w.AddGroup(home, "Clipboard");
            clip.Children.Add(Big("", "Paste", "Paste (Ctrl+V)", () => Exec(ApplicationCommands.Paste)));
            clip.Children.Add(Col(
                Small("", "Cut", "Cut (Ctrl+X)", () => Exec(ApplicationCommands.Cut)),
                Small("", "Copy", "Copy (Ctrl+C)", () => Exec(ApplicationCommands.Copy)),
                Small("", "Select all", "Select all (Ctrl+A)", () => Exec(ApplicationCommands.SelectAll))));

            var font = w.AddGroup(home, "Font");
            _fonts = Combo(140, "Font", WordFonts);
            _sizes = Combo(54, "Font size", FontSizes);
            // Only a choice the user makes applies; the boxes also change when the caret moves (UpdateState).
            void ApplyFont()
            {
                if (_updating || string.IsNullOrWhiteSpace(_fonts.Text)) return;
                var name = _fonts.Text.Trim();
                if (Sel.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily f && f.Source == name) return;
                Apply(TextElement.FontFamilyProperty, new FontFamily(name));
            }
            void ApplySize()
            {
                if (_updating || !double.TryParse(_sizes.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var pt) || pt is < 1 or > 400) return;
                if (Sel.GetPropertyValue(TextElement.FontSizeProperty) is double px && Math.Abs(px * 72 / 96 - pt) < 0.26) return;
                Apply(TextElement.FontSizeProperty, pt * 96 / 72);
            }
            _fonts.SelectionChanged += (_, _) => { if (!_updating && _fonts.IsDropDownOpen | _fonts.IsKeyboardFocusWithin) w.Dispatcher.BeginInvoke(ApplyFont); };
            _fonts.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplyFont(); };
            _sizes.SelectionChanged += (_, _) => { if (!_updating && _sizes.IsDropDownOpen | _sizes.IsKeyboardFocusWithin) w.Dispatcher.BeginInvoke(ApplySize); };
            _sizes.KeyDown += (_, e) => { if (e.Key == Key.Enter) ApplySize(); };
            _bold = Toggle(Letter("B", t => t.FontWeight = FontWeights.Bold), null, "Bold (Ctrl+B)", _ => Exec(EditingCommands.ToggleBold));
            _italic = Toggle(Letter("I", t => { t.FontStyle = FontStyles.Italic; t.FontFamily = new FontFamily("Georgia"); }), null, "Italic (Ctrl+I)", _ => Exec(EditingCommands.ToggleItalic));
            _under = Toggle(Letter("U", t => t.TextDecorations = TextDecorations.Underline), null, "Underline (Ctrl+U)", _ => ToggleDecoration(TextDecorationLocation.Underline));
            _strike = Toggle(Letter("ab", t => t.TextDecorations = TextDecorations.Strikethrough), null, "Strikethrough", _ => ToggleDecoration(TextDecorationLocation.Strikethrough));
            _sub = Toggle(Letter("x₂"), null, "Subscript (Ctrl+=)", on => Apply(Inline.BaselineAlignmentProperty, on ? BaselineAlignment.Subscript : BaselineAlignment.Baseline));
            _sup = Toggle(Letter("x²"), null, "Superscript (Ctrl+Shift++)", on => Apply(Inline.BaselineAlignmentProperty, on ? BaselineAlignment.Superscript : BaselineAlignment.Baseline));
            var color = ColorPicker(Letter("A", t => { t.FontWeight = FontWeights.SemiBold; t.FontSize = 13; }), "Font colour", "C00000",
                hex => Apply(TextElement.ForegroundProperty, Brush("#" + (hex.Length == 0 ? "000000" : hex))), "Automatic");
            var highlight = ColorPicker(Glyph("", 14), "Text highlight colour", "FFFF00",
                hex => Apply(TextElement.BackgroundProperty, hex.Length == 0 ? null : Brush("#" + hex)), "No colour", highlight: true);
            font.Children.Add(Col(
                Row(_fonts, _sizes,
                    Small("", null, "Increase font size (Ctrl+])", () => Exec(EditingCommands.IncreaseFontSize)),
                    Small("", null, "Decrease font size (Ctrl+[)", () => Exec(EditingCommands.DecreaseFontSize)),
                    Small("", null, "Clear all formatting", () => { doc.ClearFormatting(Sel); changed(); rtb.Focus(); })),
                Spacer(4),
                Row(_bold, _italic, _under, _strike, _sub, _sup, color, highlight)));

            var para = w.AddGroup(home, "Paragraph");
            foreach (var (a, glyph, tip, cmd) in new (TextAlignment, object, string, RoutedCommand)[]
                     {
                         (TextAlignment.Left, "", "Align left (Ctrl+L)", EditingCommands.AlignLeft),
                         (TextAlignment.Center, "", "Centre (Ctrl+E)", EditingCommands.AlignCenter),
                         (TextAlignment.Right, "", "Align right (Ctrl+R)", EditingCommands.AlignRight),
                         (TextAlignment.Justify, Letter("☰"), "Justify (Ctrl+J)", EditingCommands.AlignJustify),
                     })
            {
                var c = cmd;
                _align[a] = Toggle(glyph, null, tip, _ => { Exec(c); changed(); UpdateState(); });
            }
            para.Children.Add(Col(
                Row(
                    Small("", null, "Bullets (Ctrl+Shift+L)", () => { Exec(EditingCommands.ToggleBullets); changed(); }),
                    Small(Letter("1.", t => t.FontWeight = FontWeights.SemiBold), null, "Numbering (Ctrl+Shift+N)", () => { Exec(EditingCommands.ToggleNumbering); changed(); }),
                    Small("", null, "Decrease indent", () => { Exec(EditingCommands.DecreaseIndentation); changed(); }),
                    Small("", null, "Increase indent", () => { Exec(EditingCommands.IncreaseIndentation); changed(); }),
                    DropButton(Letter("↕"), null, "Line spacing", LineSpacingItems)),
                Spacer(4),
                Row(_align[TextAlignment.Left], _align[TextAlignment.Center], _align[TextAlignment.Right], _align[TextAlignment.Justify])));

            var styles = w.AddGroup(home, "Styles");
            foreach (var name in WordDoc.QuickStyles)
            {
                var n = name;
                var b = StyleButton(name);
                b.Click += (_, _) =>
                {
                    foreach (var p in SelectedParagraphs()) doc.ApplyStyle(p, n);
                    changed();
                    UpdateState();
                    rtb.Focus();
                };
                _styles[name] = b;
                styles.Children.Add(b);
            }

            var editing = w.AddGroup(home, "Editing");
            editing.Children.Add(Col(
                Small("", "Find", "Find (Ctrl+F)", () => w.ShowFind(false)),
                Small("", "Replace", "Replace (Ctrl+H)", () => w.ShowFind(true)),
                Small("", "Undo", "Undo (Ctrl+Z)", () => Exec(ApplicationCommands.Undo))));

            // ── Insert ──
            var insert = w.AddTab("Insert");
            var tables = w.AddGroup(insert, "Tables");
            tables.Children.Add(DropButton("", "Table", "Insert a table", TableItems, big: true));
            var ill = w.AddGroup(insert, "Illustrations");
            ill.Children.Add(Big("", "Picture", "Insert a picture from this computer", InsertPicture));
            var links = w.AddGroup(insert, "Links");
            links.Children.Add(Big("", "Link", "Insert a link (Ctrl+K)", InsertLink));
            var pages = w.AddGroup(insert, "Pages");
            pages.Children.Add(Big("", "Page break", "Start a new page here (Ctrl+Enter)", InsertPageBreak));
            var text = w.AddGroup(insert, "Text");
            text.Children.Add(DropButton("", "Date", "Insert today's date", DateItems, big: true));

            // ── Layout ──
            var layout = w.AddTab("Layout");
            var setup = w.AddGroup(layout, "Page setup");
            setup.Children.Add(DropButton("", "Margins", "Page margins", MarginItems, big: true));
            setup.Children.Add(DropButton("", "Orientation", "Portrait or landscape", OrientationItems, big: true));
            setup.Children.Add(DropButton("", "Size", "Paper size", SizeItems, big: true));
            var spacing = w.AddGroup(layout, "Paragraph");
            spacing.Children.Add(Col(
                Small("", "Indent more", "Increase indent", () => { Exec(EditingCommands.IncreaseIndentation); changed(); }),
                Small("", "Indent less", "Decrease indent", () => { Exec(EditingCommands.DecreaseIndentation); changed(); }),
                DropButton(Letter("↕"), "Line spacing", "Line spacing", LineSpacingItems)));

            // ── View ──
            var view = w.AddTab("View");
            var zoom = w.AddGroup(view, "Zoom");
            zoom.Children.Add(Big("", "100%", "Zoom to 100%", () => w.Zoom(1)));
            zoom.Children.Add(Big("", "Page width", "Fit the page width to the window", () =>
                w.Zoom(Math.Clamp((scroller.ViewportWidth - 56) / Math.Max(1, page.ActualWidth), 0.25, 4))));
            zoom.Children.Add(Col(
                Small("", "Zoom in", "Zoom in (Ctrl +)", () => w.Zoom(w._zoom * 1.2)),
                Small("", "Zoom out", "Zoom out (Ctrl −)", () => w.Zoom(w._zoom / 1.2))));
            var proof = w.AddGroup(view, "Proofing");
            var spell = Toggle("", "Spelling", "Underline spelling mistakes", on => rtb.SpellCheck.IsEnabled = on);
            spell.IsChecked = true;
            proof.Children.Add(Col(spell));
            var print = w.AddGroup(view, "Print");
            print.Children.Add(Big("", "Print", "Print (Ctrl+P)", w.ShowPrint));

            rtb.SelectionChanged += (_, _) => UpdateState();
            rtb.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; InsertPageBreak(); }
                else if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; InsertLink(); }
            };
            UpdateState();
        }

        private static FrameworkElement Spacer(double h) => new Border { Height = h };

        private ToggleButton StyleButton(string name)
        {
            var (size, weight, color) = name switch
            {
                "Title" => (17.0, FontWeights.Normal, "#000000"),
                "Heading 1" => (14.5, FontWeights.SemiBold, "#2F5496"),
                "Heading 2" => (13.5, FontWeights.Normal, "#2F5496"),
                "Heading 3" => (12.5, FontWeights.Normal, "#1F3763"),
                _ => (12.0, FontWeights.Normal, "#000000"),
            };
            var preview = new Border
            {
                Background = Brushes.White, BorderBrush = Brush("#D1D7DB"), BorderThickness = new Thickness(1), Height = 34, Width = 66,
                Child = new TextBlock
                {
                    Text = "AaBbCc", FontSize = size, FontWeight = weight, Foreground = Brush(color), FontFamily = new FontFamily(name == "Normal" ? "Calibri" : "Calibri Light"),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            var panel = new StackPanel();
            panel.Children.Add(preview);
            panel.Children.Add(new TextBlock { Text = name, FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) });
            var b = new ToggleButton
            {
                Content = panel, Style = (Style)Application.Current.FindResource("RibbonToggle"), Padding = new Thickness(3), Margin = new Thickness(1, 0, 1, 0),
                Focusable = false, ToolTip = $"Apply the “{name}” style to the selected paragraphs", HorizontalContentAlignment = HorizontalAlignment.Center,
            };
            AutomationName(b, "Style " + name);
            return b;
        }

        private IEnumerable<object> LineSpacingItems()
        {
            var current = SelectedParagraphs().Select(WordDoc.LineSpacingOf).DefaultIfEmpty(1).First();
            foreach (var m in new[] { 1.0, 1.15, 1.5, 2.0, 2.5, 3.0 })
            {
                var v = m;
                yield return Mi(m.ToString("0.0#", CultureInfo.CurrentCulture), null, () =>
                {
                    foreach (var p in SelectedParagraphs()) WordDoc.SetLineSpacing(p, v);
                    changed();
                    rtb.Focus();
                }, isChecked: Math.Abs(current - m) < 0.03);
            }
        }

        private IEnumerable<object> TableItems()
        {
            // Hover over the grid to choose rows × columns, click to insert.
            const int rows = 8, cols = 10;
            var label = new TextBlock { Text = "Insert table", Margin = new Thickness(2, 0, 0, 6), FontWeight = FontWeights.SemiBold };
            label.SetResourceReference(TextBlock.ForegroundProperty, "B.Text");
            var grid = new System.Windows.Controls.Primitives.UniformGrid { Rows = rows, Columns = cols };
            var cells = new Border[rows, cols];
            ContextMenu? menu = null;
            for (var r = 0; r < rows; r++)
                for (var c = 0; c < cols; c++)
                {
                    var (rr, cc) = (r, c);
                    var cell = new Border { Width = 18, Height = 18, Margin = new Thickness(1.5), BorderThickness = new Thickness(1), Background = Brushes.White, BorderBrush = Brush("#9AA5AB"), Cursor = Cursors.Hand };
                    AutomationName(cell, $"{rr + 1} × {cc + 1} table");
                    cell.MouseEnter += (_, _) =>
                    {
                        label.Text = $"{rr + 1} × {cc + 1} table";
                        for (var i = 0; i < rows; i++)
                            for (var j = 0; j < cols; j++)
                            {
                                var on = i <= rr && j <= cc;
                                cells[i, j].Background = on ? Brush("#FCE4D6") : Brushes.White;
                                cells[i, j].BorderBrush = on ? Brush("#ED7D31") : Brush("#9AA5AB");
                            }
                    };
                    cell.MouseLeftButtonUp += (_, _) =>
                    {
                        if (menu is not null) menu.IsOpen = false;
                        InsertTable(rr + 1, cc + 1);
                    };
                    cells[r, c] = cell;
                    grid.Children.Add(cell);
                }
            var panel = new StackPanel { Margin = new Thickness(8, 4, 8, 6) };
            panel.Children.Add(label);
            panel.Children.Add(grid);
            var item = new MenuItem { Header = panel, StaysOpenOnClick = true, Style = (Style)Application.Current.FindResource("PlainMenuItem") };
            item.Loaded += (_, _) => menu = FindParent<ContextMenu>(item);
            yield return item;
            yield return new Separator();
            yield return Mi("Insert table…", "", () =>
            {
                if (w.Prompt("Insert table", "Rows × columns (for example 4 × 3):", "4 × 3") is not { } t) return;
                var parts = t.Split(['x', 'X', '×', '*', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && int.TryParse(parts[0], out var r) && int.TryParse(parts[1], out var c)) InsertTable(r, c);
            });
        }

        private void InsertTable(int rows, int cols)
        {
            var table = doc.CreateTable(rows, cols);
            var p = rtb.CaretPosition.Paragraph;
            if (p is null) rtb.Document.Blocks.Add(table);
            else
            {
                p.SiblingBlocks.InsertAfter(p, table);
                // Keep a paragraph after the table so the user can type below it.
                if (table.NextBlock is null) table.SiblingBlocks.InsertAfter(table, new Paragraph());
            }
            var first = table.RowGroups[0].Rows[0].Cells[0].Blocks.FirstBlock;
            rtb.CaretPosition = first.ContentStart;
            changed();
            rtb.Focus();
        }

        private void InsertPicture()
        {
            var dlg = new OpenFileDialog { Title = "Insert picture", Filter = "Pictures|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff|All files|*.*" };
            if (dlg.ShowDialog(w) != true) return;
            try
            {
                var at = Sel.IsEmpty ? rtb.CaretPosition : DeleteSelection();
                WordDoc.CreatePicture(dlg.FileName, rtb.ActualWidth > 0 ? rtb.ActualWidth : doc.PageWidth - doc.Page.Margin.Left - doc.Page.Margin.Right,
                    at.GetInsertionPosition(LogicalDirection.Forward));
                changed();
            }
            catch (Exception ex) { MessageBox.Show(w, "This picture could not be inserted (" + ex.Message + ").", "LanChat"); }
            rtb.Focus();
        }

        private TextPointer DeleteSelection()
        {
            Sel.Text = "";
            return rtb.CaretPosition;
        }

        private void InsertLink()
        {
            var existing = Sel.Start.Parent is TextElement te ? FindParent<Hyperlink>(te) : null;
            var address = w.Prompt("Insert link", "Web address (for example https://example.com):", existing?.NavigateUri?.ToString() ?? "https://");
            if (string.IsNullOrWhiteSpace(address)) return;
            address = address.Trim();
            if (!address.Contains("://", StringComparison.Ordinal) && !address.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
                address = (address.Contains('@') ? "mailto:" : "https://") + address;
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) { MessageBox.Show(w, "That is not a valid address.", "LanChat"); return; }
            if (existing is not null) { existing.NavigateUri = uri; existing.ToolTip = uri.ToString(); }
            else if (!Sel.IsEmpty) WordDoc.LinkRange(Sel.Start, Sel.End, uri);
            else WordDoc.CreateLink(uri.ToString(), uri, rtb.CaretPosition.GetInsertionPosition(LogicalDirection.Forward));
            changed();
            rtb.Focus();
        }

        private void InsertPageBreak()
        {
            var at = Sel.IsEmpty ? rtb.CaretPosition : DeleteSelection();
            WordDoc.CreatePageBreak(at.GetInsertionPosition(LogicalDirection.Forward));
            changed();
            rtb.Focus();
        }

        private IEnumerable<object> DateItems()
        {
            var now = DateTime.Now;
            foreach (var f in new[] { "D", "d", "MMMM d, yyyy", "dd MMMM yyyy", "yyyy-MM-dd", "g" })
            {
                var text = now.ToString(f, CultureInfo.CurrentCulture);
                yield return Mi(text, null, () =>
                {
                    Sel.Text = text;
                    rtb.CaretPosition = Sel.End;
                    changed();
                    rtb.Focus();
                });
            }
        }

        private void SetPage(WordDoc.PageSetup p)
        {
            doc.SetPage(p);
            relayout();
            changed();
        }

        private IEnumerable<object> MarginItems()
        {
            var m = doc.Page.Margin;
            foreach (var (name, t) in new[]
                     {
                         ("Normal — 1\" all round", new Thickness(96)),
                         ("Narrow — 0.5\"", new Thickness(48)),
                         ("Moderate — 1\" top/bottom, 0.75\" sides", new Thickness(72, 96, 72, 96)),
                         ("Wide — 1\" top/bottom, 2\" sides", new Thickness(192, 96, 192, 96)),
                     })
            {
                var th = t;
                var on = Math.Abs(m.Left - t.Left) < 1 && Math.Abs(m.Top - t.Top) < 1 && Math.Abs(m.Right - t.Right) < 1;
                yield return Mi(name, "", () => SetPage(doc.Page with { Margin = th }), isChecked: on);
            }
        }

        private IEnumerable<object> OrientationItems()
        {
            var p = doc.Page;
            double shortSide = Math.Min(p.Width, p.Height), longSide = Math.Max(p.Width, p.Height);
            yield return Mi("Portrait", "", () => SetPage(p with { Width = shortSide, Height = longSide }), isChecked: !p.Landscape);
            yield return Mi("Landscape", "", () => SetPage(p with { Width = longSide, Height = shortSide }), isChecked: p.Landscape);
        }

        private IEnumerable<object> SizeItems()
        {
            var p = doc.Page;
            foreach (var (name, size) in new[] { ("Letter — 8.5\" × 11\"", PrintSettings.Letter), ("A4 — 21 × 29.7 cm", PrintSettings.A4), ("Legal — 8.5\" × 14\"", new Size(816, 1344)) })
            {
                var s = size;
                var on = Math.Abs(Math.Min(p.Width, p.Height) - s.Width) < 2 && Math.Abs(Math.Max(p.Width, p.Height) - s.Height) < 2;
                yield return Mi(name, null, () => SetPage(p.Landscape ? p with { Width = s.Height, Height = s.Width } : p with { Width = s.Width, Height = s.Height }), isChecked: on);
            }
        }

        /// <summary>Keeps the ribbon in step with the selection (font, size, B/I/U, alignment, style).</summary>
        private void UpdateState()
        {
            if (_fonts is null || _sizes is null) return;
            _updating = true;
            try
            {
                _fonts.Text = Sel.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily ff ? ff.Source : "";
                _sizes.Text = Sel.GetPropertyValue(TextElement.FontSizeProperty) is double px ? (Math.Round(px * 72 / 96 * 2) / 2).ToString(CultureInfo.CurrentCulture) : "";
                _bold!.IsChecked = Sel.GetPropertyValue(TextElement.FontWeightProperty) is FontWeight fw && fw.ToOpenTypeWeight() >= 600;
                _italic!.IsChecked = Sel.GetPropertyValue(TextElement.FontStyleProperty) is FontStyle fs && fs != FontStyles.Normal;
                _under!.IsChecked = Has(TextDecorationLocation.Underline);
                _strike!.IsChecked = Has(TextDecorationLocation.Strikethrough);
                var baseline = Sel.GetPropertyValue(Inline.BaselineAlignmentProperty);
                _sub!.IsChecked = baseline is BaselineAlignment.Subscript;
                _sup!.IsChecked = baseline is BaselineAlignment.Superscript;
                var align = Sel.GetPropertyValue(Paragraph.TextAlignmentProperty);
                foreach (var (a, b) in _align) b.IsChecked = align is TextAlignment ta && ta == a;
                var style = Sel.Start.Paragraph is { } p ? doc.StyleNameOf(p) : "";
                foreach (var (name, b) in _styles) b.IsChecked = string.Equals(name, style, StringComparison.OrdinalIgnoreCase);
            }
            finally { _updating = false; }
        }

        // ── right-click menu ──

        public void FillMenu(ContextMenu menu)
        {
            menu.Items.Clear();
            var at = rtb.GetPositionFromPoint(Mouse.GetPosition(rtb), true) ?? rtb.CaretPosition;
            if (rtb.SpellCheck.IsEnabled && rtb.GetSpellingError(at) is { } error)
            {
                var any = false;
                foreach (var s in error.Suggestions.Take(6))
                {
                    var word = s;
                    var mi = Mi(word, null, () => { error.Correct(word); changed(); });
                    mi.FontWeight = FontWeights.SemiBold;
                    menu.Items.Add(mi);
                    any = true;
                }
                if (!any) menu.Items.Add(Mi("(no suggestions)", null, () => { }, enabled: false));
                menu.Items.Add(Mi("Ignore all", "", error.IgnoreAll));
                menu.Items.Add(new Separator());
            }
            menu.Items.Add(Mi("Cut", "", () => Exec(ApplicationCommands.Cut), "Ctrl+X", enabled: !Sel.IsEmpty));
            menu.Items.Add(Mi("Copy", "", () => Exec(ApplicationCommands.Copy), "Ctrl+C", enabled: !Sel.IsEmpty));
            menu.Items.Add(Mi("Paste", "", () => Exec(ApplicationCommands.Paste), "Ctrl+V", enabled: Clipboard.ContainsText() || Clipboard.ContainsImage()));
            menu.Items.Add(new Separator());
            menu.Items.Add(Mi("Bold", "", () => Exec(EditingCommands.ToggleBold), "Ctrl+B"));
            menu.Items.Add(Mi("Italic", "", () => Exec(EditingCommands.ToggleItalic), "Ctrl+I"));
            menu.Items.Add(Mi("Underline", "", () => ToggleDecoration(TextDecorationLocation.Underline), "Ctrl+U"));
            menu.Items.Add(Sub("Paragraph", "",
                Mi("Align left", "", () => Exec(EditingCommands.AlignLeft), "Ctrl+L"),
                Mi("Centre", "", () => Exec(EditingCommands.AlignCenter), "Ctrl+E"),
                Mi("Align right", "", () => Exec(EditingCommands.AlignRight), "Ctrl+R"),
                Mi("Justify", null, () => Exec(EditingCommands.AlignJustify), "Ctrl+J"),
                new Separator(),
                Mi("Bullets", "", () => Exec(EditingCommands.ToggleBullets)),
                Mi("Numbering", null, () => Exec(EditingCommands.ToggleNumbering))));
            menu.Items.Add(Sub("Style", "", WordDoc.QuickStyles.Select(n => (object)Mi(n, null, () =>
            {
                foreach (var p in SelectedParagraphs()) doc.ApplyStyle(p, n);
                changed();
                UpdateState();
            })).ToArray()));
            menu.Items.Add(Mi("Clear formatting", "", () => { doc.ClearFormatting(Sel); changed(); }));
            menu.Items.Add(new Separator());
            var link = Sel.Start.Parent is TextElement te ? FindParent<Hyperlink>(te) : null;
            menu.Items.Add(Mi(link is null ? "Link…" : "Edit link…", "", InsertLink, "Ctrl+K"));
            if (link?.NavigateUri is { } uri)
            {
                menu.Items.Add(Mi("Open link", "", () => Helpers.Shell.Open(uri.ToString())));
                menu.Items.Add(Mi("Remove link", "", () =>
                {
                    // Move the link's content out and drop the link.
                    var inlines = link.Inlines.ToList();
                    var target = link.SiblingInlines;
                    foreach (var i in inlines)
                    {
                        link.Inlines.Remove(i);
                        if (i is Run r) r.ClearValue(TextElement.ForegroundProperty);
                        target.InsertBefore(link, i);
                    }
                    target.Remove(link);
                    changed();
                }));
            }
            menu.Items.Add(Mi("Find…", "", () => w.ShowFind(false), "Ctrl+F"));
            menu.Items.Add(Mi("Select all", "", () => Exec(ApplicationCommands.SelectAll), "Ctrl+A"));
        }

        // ── find & replace (within runs of text) ──

        private List<Run> Runs()
        {
            var list = new List<Run>();
            for (var p = rtb.Document.ContentStart; p is not null; p = p.GetNextContextPosition(LogicalDirection.Forward))
                if (p.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.ElementStart && p.GetAdjacentElement(LogicalDirection.Forward) is Run r)
                    list.Add(r);
            return list;
        }

        public bool Find(string term, bool matchCase, bool backwards)
        {
            var cmp = matchCase ? StringComparison.CurrentCulture : StringComparison.CurrentCultureIgnoreCase;
            var runs = Runs();
            if (runs.Count == 0) return false;
            var from = backwards ? Sel.Start : Sel.End;
            var start = runs.FindIndex(r => r.ContentEnd.CompareTo(from) >= 0);
            if (start < 0) start = backwards ? runs.Count - 1 : 0;
            for (var k = 0; k <= runs.Count; k++)
            {
                var i = backwards ? ((start - k) % runs.Count + runs.Count) % runs.Count : (start + k) % runs.Count;
                var run = runs[i];
                var text = run.Text;
                var inRun = run.ContentStart.CompareTo(from) <= 0 && run.ContentEnd.CompareTo(from) >= 0;
                var offset = inRun ? run.ContentStart.GetOffsetToPosition(from) : -1;
                int found;
                if (!backwards) found = text.IndexOf(term, k == 0 && inRun ? Math.Clamp(offset, 0, text.Length) : 0, cmp);
                else
                {
                    var limit = k == 0 && inRun ? offset - 1 : text.Length - 1;
                    found = limit < 0 ? -1 : text.LastIndexOf(term, Math.Min(limit, text.Length - 1), cmp);
                    if (found >= 0 && k == 0 && inRun && found + term.Length > offset) found = -1;
                }
                if (k == runs.Count && found >= 0 && !inRun) found = -1;
                if (found < 0) continue;
                var s = run.ContentStart.GetPositionAtOffset(found)!;
                var e = s.GetPositionAtOffset(term.Length)!;
                Sel.Select(s, e);
                (s.Paragraph as FrameworkContentElement)?.BringIntoView();
                return true;
            }
            return false;
        }

        public bool ReplaceOne(string term, string replacement, bool matchCase)
        {
            var cmp = matchCase ? StringComparison.CurrentCulture : StringComparison.CurrentCultureIgnoreCase;
            if (!string.Equals(Sel.Text, term, cmp)) return Find(term, matchCase, false) && ReplaceOne(term, replacement, matchCase);
            Sel.Text = replacement;
            Sel.Select(Sel.End, Sel.End);
            changed();
            return true;
        }

        public int ReplaceAll(string term, string replacement, bool matchCase)
        {
            var cmp = matchCase ? StringComparison.CurrentCulture : StringComparison.CurrentCultureIgnoreCase;
            var count = 0;
            rtb.BeginChange();
            try
            {
                foreach (var run in Runs())
                {
                    var text = run.Text;
                    var n = 0;
                    for (var i = text.IndexOf(term, cmp); i >= 0; i = text.IndexOf(term, i + term.Length, cmp)) n++;
                    if (n == 0) continue;
                    run.Text = text.Replace(term, replacement, cmp);
                    count += n;
                }
            }
            finally { rtb.EndChange(); }
            if (count > 0) changed();
            return count;
        }
    }
}
