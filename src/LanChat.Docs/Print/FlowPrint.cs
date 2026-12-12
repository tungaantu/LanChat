using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace LanChat.Docs.Print;

/// <summary>Word documents: a copy of the editor's FlowDocument laid out on real pages.</summary>
internal sealed class WordPrintJob(WordDoc doc) : PrintJob
{
    public static PrintSettings DefaultsFor(WordDoc doc)
    {
        var p = doc.Page;
        var a4 = Math.Abs(Math.Min(p.Width, p.Height) - PrintSettings.A4.Width) < 4;
        return new PrintSettings
        {
            Paper = a4 ? PrintSettings.A4 : new Size(Math.Min(p.Width, p.Height), Math.Max(p.Width, p.Height)),
            Landscape = p.Landscape,
            Margin = p.Margin,
        };
    }

    public override DocumentPaginator CreatePaginator(PrintSettings settings) =>
        FlowPrint.Paginate(FlowPrint.Clone(doc.Document, WordDoc.IsPageBreak), settings);
}

/// <summary>Text files: monospaced lines on pages.</summary>
internal sealed class TextPrintJob(string text) : PrintJob
{
    public override DocumentPaginator CreatePaginator(PrintSettings settings)
    {
        var doc = new FlowDocument { FontFamily = new FontFamily("Consolas"), FontSize = 13 };
        var lines = text.Replace("\r\n", "\n").Split('\n');
        // Paragraphs of up to 200 lines keep layout fast on long files.
        for (var i = 0; i < lines.Length; i += 200)
        {
            var p = new Paragraph { Margin = new Thickness(0) };
            for (var j = i; j < Math.Min(lines.Length, i + 200); j++)
            {
                if (j > i) p.Inlines.Add(new LineBreak());
                if (lines[j].Length > 0) p.Inlines.Add(new Run(lines[j].Replace("\t", "    ")));
            }
            doc.Blocks.Add(p);
        }
        return FlowPrint.Paginate(doc, settings);
    }
}

public static class FlowPrint
{
    /// <summary>Lays a flow document out on the chosen pages (one column, margins as padding).</summary>
    public static DocumentPaginator Paginate(FlowDocument doc, PrintSettings s)
    {
        var page = s.PageSize;
        doc.PageWidth = page.Width;
        doc.PageHeight = page.Height;
        doc.PagePadding = s.Margin;
        doc.ColumnGap = 0;
        doc.ColumnWidth = page.Width;
        doc.IsColumnWidthFlexible = false;
        doc.Background = Brushes.White;
        var paginator = ((IDocumentPaginatorSource)doc).DocumentPaginator;
        paginator.PageSize = page;
        return paginator;
    }

    /// <summary>
    /// Deep copy of a flow document (the editor's document can't be shared with a paginator). Local property values
    /// are copied; pictures and read-only blocks are copied by hand because UI elements can't be cloned generically.
    /// Page-break markers start a new page.
    /// </summary>
    public static FlowDocument Clone(FlowDocument source, Func<Inline, bool>? isPageBreak = null)
    {
        var copy = new FlowDocument();
        CopyProps(source, copy);
        foreach (var b in source.Blocks) foreach (var c in CloneBlock(b, isPageBreak)) copy.Blocks.Add(c);
        return copy;
    }

    private static void CopyProps(DependencyObject from, DependencyObject to)
    {
        var e = from.GetLocalValueEnumerator();
        while (e.MoveNext())
        {
            var entry = e.Current;
            if (entry.Property.ReadOnly || entry.Property == FrameworkContentElement.TagProperty
                || entry.Property == FrameworkContentElement.ToolTipProperty || entry.Property == FrameworkContentElement.NameProperty) continue;
            if (entry.Value is System.Windows.Expression) continue;
            try { to.SetValue(entry.Property, entry.Value); } catch { /* property not settable on the copy */ }
        }
    }

    private static IEnumerable<Block> CloneBlock(Block b, Func<Inline, bool>? isPageBreak)
    {
        switch (b)
        {
            case Paragraph p:
                foreach (var part in CloneParagraph(p, isPageBreak)) yield return part;
                break;
            case List l:
            {
                var nl = new List();
                CopyProps(l, nl);
                foreach (var item in l.ListItems)
                {
                    var ni = new ListItem();
                    CopyProps(item, ni);
                    foreach (var c in item.Blocks) foreach (var cc in CloneBlock(c, isPageBreak)) ni.Blocks.Add(cc);
                    nl.ListItems.Add(ni);
                }
                yield return nl;
                break;
            }
            case Table t:
            {
                var nt = new Table();
                CopyProps(t, nt);
                foreach (var col in t.Columns) { var nc = new TableColumn(); CopyProps(col, nc); nt.Columns.Add(nc); }
                foreach (var g in t.RowGroups)
                {
                    var ng = new TableRowGroup();
                    CopyProps(g, ng);
                    foreach (var row in g.Rows)
                    {
                        var nr = new TableRow();
                        CopyProps(row, nr);
                        foreach (var cell in row.Cells)
                        {
                            var ncell = new TableCell();
                            CopyProps(cell, ncell);
                            foreach (var c in cell.Blocks) foreach (var cc in CloneBlock(c, null)) ncell.Blocks.Add(cc);
                            nr.Cells.Add(ncell);
                        }
                        ng.Rows.Add(nr);
                    }
                    nt.RowGroups.Add(ng);
                }
                yield return nt;
                break;
            }
            case Section s:
            {
                var ns = new Section();
                CopyProps(s, ns);
                foreach (var c in s.Blocks) foreach (var cc in CloneBlock(c, isPageBreak)) ns.Blocks.Add(cc);
                yield return ns;
                break;
            }
            case BlockUIContainer u:
            {
                var nu = new BlockUIContainer();
                CopyProps(u, nu);
                nu.Child = CloneElement(u.Child, forPrint: true);
                yield return nu;
                break;
            }
        }
    }

    private static IEnumerable<Paragraph> CloneParagraph(Paragraph p, Func<Inline, bool>? isPageBreak)
    {
        var current = new Paragraph();
        CopyProps(p, current);
        foreach (var inline in p.Inlines)
        {
            if (isPageBreak?.Invoke(inline) == true)
            {
                yield return current;
                current = new Paragraph();
                CopyProps(p, current);
                current.BreakPageBefore = true;
                continue;
            }
            if (CloneInline(inline) is { } c) current.Inlines.Add(c);
        }
        yield return current;
    }

    private static Inline? CloneInline(Inline i)
    {
        Inline? copy = i switch
        {
            Run r => new Run(r.Text),
            LineBreak => new LineBreak(),
            Hyperlink => new Hyperlink(),
            Bold => new Bold(),
            Italic => new Italic(),
            Underline => new Underline(),
            Span => new Span(),
            InlineUIContainer u => new InlineUIContainer { Child = CloneElement(u.Child, forPrint: true) },
            _ => null,
        };
        if (copy is null) return null;
        CopyProps(i, copy);
        if (i is Span s && copy is Span ns)
            foreach (var c in s.Inlines) if (CloneInline(c) is { } cc) ns.Inlines.Add(cc);
        return copy;
    }

    private static UIElement? CloneElement(UIElement? e, bool forPrint)
    {
        switch (e)
        {
            case Image img:
                return new Image { Source = img.Source, Width = img.Width, Height = img.Height, Stretch = img.Stretch };
            case TextBlock tb:
                return new TextBlock
                {
                    Text = tb.Text, FontFamily = tb.FontFamily, FontSize = tb.FontSize, FontWeight = tb.FontWeight, FontStyle = tb.FontStyle,
                    Foreground = forPrint ? Brushes.Black : tb.Foreground, Background = forPrint ? null : tb.Background,
                    TextWrapping = tb.TextWrapping, Padding = tb.Padding, Margin = tb.Margin, TextAlignment = tb.TextAlignment,
                };
            case Border bd:
                return new Border
                {
                    Width = bd.Width, Height = bd.Height, Background = bd.Background, BorderBrush = bd.BorderBrush, BorderThickness = bd.BorderThickness,
                    CornerRadius = bd.CornerRadius, Padding = bd.Padding, Child = CloneElement(bd.Child, forPrint),
                };
            default:
                return null;
        }
    }
}
