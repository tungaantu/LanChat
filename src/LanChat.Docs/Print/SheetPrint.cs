using System.Globalization;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace LanChat.Docs.Print;

internal sealed class SheetPrintJob(SheetDoc doc, int sheet) : PrintJob
{
    public override bool IsSheet => true;
    public override bool HasManySheets => doc.Sheets.Count > 1;

    public override DocumentPaginator CreatePaginator(PrintSettings settings)
    {
        int[] sheets = settings.AllSheets ? [.. Enumerable.Range(0, doc.Sheets.Count)] : [sheet];
        return new SheetPaginator(doc, sheets, settings);
    }
}

/// <summary>
/// Prints the used area of sheets like Excel does: pages go down, then over; formatting (fonts, fills, borders,
/// alignment, merged cells) is drawn; optional grid lines; optional fit-all-columns-on-one-page-width.
/// </summary>
public sealed class SheetPaginator : DocumentPaginator
{
    private sealed record PageSpec(int Sheet, int R1, int R2, int C1, int C2, double Scale, int Number, int Count);

    private static readonly Brush GridBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD0)));
    private static readonly Brush FooterBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x70, 0x70, 0x70)));
    private static readonly Dictionary<string, Brush> Brushes = [];

    private readonly SheetDoc _doc;
    private readonly PrintSettings _s;
    private readonly List<PageSpec> _pages = [];

    public SheetPaginator(SheetDoc doc, IReadOnlyList<int> sheets, PrintSettings settings)
    {
        _doc = doc;
        _s = settings;
        PageSize = settings.PageSize;
        foreach (var sh in sheets) Layout(sh);
        if (_pages.Count == 0) _pages.Add(new PageSpec(sheets.Count > 0 ? sheets[0] : 0, 0, -1, 0, -1, 1, 1, 1));
    }

    private static Brush Frozen(Brush b) { b.Freeze(); return b; }

    private static Brush BrushOf(string hex)
    {
        lock (Brushes)
        {
            if (!Brushes.TryGetValue(hex, out var b))
            {
                b = Frozen(new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex)));
                Brushes[hex] = b;
            }
            return b;
        }
    }

    private void Layout(int sheet)
    {
        var (rows, cols) = _doc.UsedSize(sheet);
        if (rows == 0 || cols == 0)
        {
            _pages.Add(new PageSpec(sheet, 0, -1, 0, -1, 1, 1, 1));
            return;
        }
        // A merged area that sticks out of the used area is printed whole.
        foreach (var m in _doc.Merges(sheet))
            if (m.Row1 < rows && m.Col1 < cols) { rows = Math.Max(rows, m.Row2 + 1); cols = Math.Max(cols, m.Col2 + 1); }
        var widths = _doc.Sheets[sheet].ColumnWidths;
        double W(int c) => c < widths.Length ? widths[c] : _doc.DefaultColumnPixels;
        // Like Excel, text running on past the last used column (e.g. a long note in A1) is printed whole.
        var used = cols;
        for (var r = 0; r < Math.Min(rows, 5000); r++)
        {
            var c = used - 1;
            while (c >= 0 && _doc.Text(sheet, r, c).Length == 0) c--;
            if (c < 0) continue;
            var f = _doc.GetFormat(sheet, r, c);
            if (f.Wrap || f.EffectiveAlign != HAlign.Left || _doc.MergeAt(sheet, r, c) is not null) continue;
            var need = Measure(sheet, r, c).Width + 6;
            var end = c;
            for (var have = W(c); have < need && end < SheetDoc.MaxCols - 1; have += W(end)) end++;
            cols = Math.Max(cols, end + 1);
        }
        var area = _s.Printable;
        var total = Enumerable.Range(0, cols).Sum(W);
        var scale = _s.FitWidth ? Math.Clamp(area.Width / total, 0.1, 1) : 1;

        var colBands = Bands(cols, c => W(c) * scale, area.Width);
        var rowBands = Bands(rows, r => _doc.RowHeight(sheet, r) * scale, area.Height);
        var count = colBands.Count * rowBands.Count;
        var n = 0;
        foreach (var (c1, c2) in colBands)
            foreach (var (r1, r2) in rowBands)
                _pages.Add(new PageSpec(sheet, r1, r2, c1, c2, scale, ++n, count));
    }

    private static List<(int From, int To)> Bands(int count, Func<int, double> size, double room)
    {
        var bands = new List<(int, int)>();
        var start = 0;
        double used = 0;
        for (var i = 0; i < count; i++)
        {
            var s = size(i);
            if (i > start && used + s > room + 0.01)
            {
                bands.Add((start, i - 1));
                start = i;
                used = 0;
            }
            used += s;
        }
        bands.Add((start, count - 1));
        return bands;
    }

    public override bool IsPageCountValid => true;
    public override int PageCount => _pages.Count;
    public override Size PageSize { get; set; }
    public override IDocumentPaginatorSource? Source => null;

    public override DocumentPage GetPage(int pageNumber)
    {
        if (pageNumber < 0 || pageNumber >= _pages.Count) return DocumentPage.Missing;
        var spec = _pages[pageNumber];
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(System.Windows.Media.Brushes.White, null, new Rect(PageSize));
            if (spec.R2 >= spec.R1) DrawCells(dc, spec);
            DrawFooter(dc, spec, pageNumber);
        }
        return new DocumentPage(visual, PageSize, new Rect(PageSize), _s.Printable);
    }

    private void DrawFooter(DrawingContext dc, PageSpec spec, int pageNumber)
    {
        var name = _doc.Sheets[spec.Sheet].Name;
        var text = spec.Count > 1 ? $"{name}  ·  page {spec.Number} of {spec.Count}" : name;
        if (_pages.Count > 1 && _s.AllSheets) text += $"  ·  {pageNumber + 1}/{_pages.Count}";
        var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 11, FooterBrush, 1.0);
        var bottom = PageSize.Height - Math.Max(_s.Margin.Bottom, 20);
        var y = bottom + (Math.Max(_s.Margin.Bottom, 20) - ft.Height) / 2;
        dc.DrawText(ft, new Point((PageSize.Width - ft.Width) / 2, Math.Min(y, PageSize.Height - ft.Height - 4)));
    }

    private void DrawCells(DrawingContext dc, PageSpec p)
    {
        var sheet = p.Sheet;
        var widths = _doc.Sheets[sheet].ColumnWidths;
        double W(int c) => c < widths.Length ? widths[c] : _doc.DefaultColumnPixels;
        var xs = new double[p.C2 - p.C1 + 2];
        for (var c = p.C1; c <= p.C2; c++) xs[c - p.C1 + 1] = xs[c - p.C1] + W(c);
        var ys = new double[p.R2 - p.R1 + 2];
        for (var r = p.R1; r <= p.R2; r++) ys[r - p.R1 + 1] = ys[r - p.R1] + _doc.RowHeight(sheet, r);
        double X(int c) => xs[Math.Clamp(c - p.C1, 0, xs.Length - 1)];
        double Y(int r) => ys[Math.Clamp(r - p.R1, 0, ys.Length - 1)];
        var band = new Rect(0, 0, xs[^1], ys[^1]);

        var area = _s.Printable;
        dc.PushTransform(new TranslateTransform(area.X, area.Y));
        dc.PushTransform(new ScaleTransform(p.Scale, p.Scale));
        dc.PushClip(new RectangleGeometry(band));

        var merges = _doc.Merges(sheet).Where(m => m.Intersects(new CellRange(p.R1, p.C1, p.R2, p.C2))).ToList();
        CellRange? MergeOf(int r, int c) { foreach (var m in merges) if (m.Contains(r, c)) return m; return null; }
        Rect CellRect(int r, int c) => new(X(c), Y(r), X(c + 1) - X(c), Y(r + 1) - Y(r));
        Rect MergeRect(CellRange m)
        {
            // The full merged area, even if part of it is on another page (the clip cuts it).
            double x1 = X(p.C1), y1 = Y(p.R1);
            for (var c = m.Col1; c < p.C1; c++) x1 -= W(c);
            for (var r = m.Row1; r < p.R1; r++) y1 -= _doc.RowHeight(sheet, r);
            var x = m.Col1 >= p.C1 ? X(m.Col1) : x1;
            var y = m.Row1 >= p.R1 ? Y(m.Row1) : y1;
            double w = 0, h = 0;
            for (var c = m.Col1; c <= m.Col2; c++) w += W(c);
            for (var r = m.Row1; r <= m.Row2; r++) h += _doc.RowHeight(sheet, r);
            return new Rect(x, y, w, h);
        }

        // 1. fills
        for (var r = p.R1; r <= p.R2; r++)
            for (var c = p.C1; c <= p.C2; c++)
                if (_doc.GetFormat(sheet, r, c).Fill is { } fill) dc.DrawRectangle(BrushOf(fill), null, CellRect(r, c));

        // 2. grid lines (not inside merged areas)
        if (_s.Gridlines)
        {
            var pen = new Pen(GridBrush, 0.6 / p.Scale);
            pen.Freeze();
            foreach (var x in xs) dc.DrawLine(pen, new Point(x, 0), new Point(x, band.Height));
            foreach (var y in ys) dc.DrawLine(pen, new Point(0, y), new Point(band.Width, y));
        }
        foreach (var m in merges)
        {
            var rect = MergeRect(m);
            var fill = _doc.GetFormat(sheet, m.Row1, m.Col1).Fill;
            var inner = rect;
            if (_s.Gridlines) inner.Inflate(-0.6 / p.Scale, -0.6 / p.Scale);
            if (inner.Width > 0 && inner.Height > 0) dc.DrawRectangle(fill is null ? System.Windows.Media.Brushes.White : BrushOf(fill), null, inner);
        }

        // 3. text
        for (var r = p.R1; r <= p.R2; r++)
        {
            for (var c = p.C1; c <= p.C2; c++)
            {
                var m = MergeOf(r, c);
                Rect rect;
                if (m is { } mm)
                {
                    // Draw merged text once: at its top-left cell, or at the first cell of it on this page.
                    if (r != Math.Max(mm.Row1, p.R1) || c != Math.Max(mm.Col1, p.C1)) continue;
                    rect = MergeRect(mm);
                    DrawText(dc, sheet, mm.Row1, mm.Col1, rect, rect);
                    continue;
                }
                var text = _doc.Text(sheet, r, c);
                if (text.Length == 0) continue;
                rect = CellRect(r, c);
                var room = rect;
                var fmt = _doc.GetFormat(sheet, r, c);
                if (!fmt.Wrap && fmt.EffectiveAlign == HAlign.Left)
                {
                    // Text runs on into empty cells to its right, as in Excel.
                    var next = c + 1;
                    while (next <= p.C2 && _doc.Text(sheet, r, next).Length == 0 && MergeOf(r, next) is null) next++;
                    room = new Rect(rect.X, rect.Y, X(next) - rect.X, rect.Height);
                }
                DrawText(dc, sheet, r, c, rect, room);
            }
        }

        // 4. borders
        for (var r = p.R1; r <= p.R2; r++)
            for (var c = p.C1; c <= p.C2; c++)
            {
                var f = _doc.GetFormat(sheet, r, c);
                if (f.Borders == Edges.None) continue;
                var rect = CellRect(r, c);
                var pen = new Pen(System.Windows.Media.Brushes.Black, (f.ThickBorders ? 1.6 : 0.8) / p.Scale);
                if (f.Borders.HasFlag(Edges.Left)) dc.DrawLine(pen, rect.TopLeft, rect.BottomLeft);
                if (f.Borders.HasFlag(Edges.Top)) dc.DrawLine(pen, rect.TopLeft, rect.TopRight);
                if (f.Borders.HasFlag(Edges.Right)) dc.DrawLine(pen, rect.TopRight, rect.BottomRight);
                if (f.Borders.HasFlag(Edges.Bottom)) dc.DrawLine(pen, rect.BottomLeft, rect.BottomRight);
            }

        dc.Pop();
        dc.Pop();
        dc.Pop();
    }

    /// <summary>A cell's text laid out in its font (one line).</summary>
    private FormattedText Measure(int sheet, int r, int c)
    {
        var f = _doc.GetFormat(sheet, r, c);
        var size = (f.Size > 0 ? f.Size : _doc.DefaultSize) * 96 / 72;
        var face = new Typeface(new FontFamily(f.Font ?? _doc.DefaultFont), f.Italic ? FontStyles.Italic : FontStyles.Normal,
            f.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        var brush = f.Color is { } col ? BrushOf(col) : System.Windows.Media.Brushes.Black;
        return new FormattedText(_doc.Text(sheet, r, c), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, brush, 1.0);
    }

    private void DrawText(DrawingContext dc, int sheet, int r, int c, Rect cell, Rect room)
    {
        if (_doc.Text(sheet, r, c).Length == 0) return;
        var f = _doc.GetFormat(sheet, r, c);
        var ft = Measure(sheet, r, c);
        var deco = new TextDecorationCollection();
        if (f.Underline) deco.Add(TextDecorations.Underline);
        if (f.Strike) deco.Add(TextDecorations.Strikethrough);
        if (deco.Count > 0) ft.SetTextDecorations(deco);
        const double pad = 3;
        if (f.Wrap)
        {
            ft.MaxTextWidth = Math.Max(4, cell.Width - pad * 2);
            ft.TextAlignment = f.EffectiveAlign switch { HAlign.Center => TextAlignment.Center, HAlign.Right => TextAlignment.Right, _ => TextAlignment.Left };
        }
        else ft.Trimming = TextTrimming.None;
        double x = f.Wrap ? cell.X + pad : f.EffectiveAlign switch
        {
            HAlign.Center => cell.X + (cell.Width - ft.Width) / 2,
            HAlign.Right => cell.Right - pad - ft.Width,
            _ => cell.X + pad,
        };
        var y = f.VAlign switch
        {
            VAlign.Top => cell.Y + 1,
            VAlign.Center => cell.Y + (cell.Height - ft.Height) / 2,
            _ => cell.Bottom - ft.Height - 1,
        };
        var clip = f.Wrap || f.EffectiveAlign != HAlign.Left ? cell : room;
        dc.PushClip(new RectangleGeometry(clip));
        dc.DrawText(ft, new Point(x, y));
        dc.Pop();
    }
}
