using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace LanChat.Docs;

public sealed partial class SheetDoc
{
    // ───────────────────────── reading formats ─────────────────────────

    /// <summary>How a cell looks (from the format cache; empty cells without a style are <see cref="CellFormat.Default"/>).</summary>
    public CellFormat GetFormat(int sheet, int row, int col) =>
        _sheets[sheet].Formats.TryGetValue((row, col), out var f) ? f : CellFormat.Default;

    /// <summary>Row height in pixels (custom heights from the file, or taller rows for big fonts / wrapped text).</summary>
    public double RowHeight(int sheet, int row) =>
        _sheets[sheet].RowHeights.TryGetValue(row, out var h) ? h : DefaultRowHeight;

    /// <summary>The merged area a cell belongs to, if any.</summary>
    public CellRange? MergeAt(int sheet, int row, int col)
    {
        foreach (var m in _sheets[sheet].Merges) if (m.Contains(row, col)) return m;
        return null;
    }

    public IReadOnlyList<CellRange> Merges(int sheet) => _sheets[sheet].Merges;

    private CellFormat ReadFormat(IXLCell cell)
    {
        IXLStyle st;
        try { st = cell.Style; } catch { return CellFormat.Default; }
        var f = st.Font;
        var isNumber = cell.DataType is XLDataType.Number or XLDataType.DateTime or XLDataType.TimeSpan;
        string? fill = null;
        try { if (st.Fill.PatternType != XLFillPatternValues.None) fill = Hex(st.Fill.BackgroundColor, false); } catch { /* no fill */ }
        var color = Hex(f.FontColor, true);
        var b = st.Border;
        var edges = Edges.None;
        var thick = false;
        void Edge(XLBorderStyleValues v, Edges e)
        {
            if (v == XLBorderStyleValues.None) return;
            edges |= e;
            if (v is XLBorderStyleValues.Medium or XLBorderStyleValues.Thick or XLBorderStyleValues.Double) thick = true;
        }
        Edge(b.LeftBorder, Edges.Left);
        Edge(b.TopBorder, Edges.Top);
        Edge(b.RightBorder, Edges.Right);
        Edge(b.BottomBorder, Edges.Bottom);
        var a = st.Alignment;
        var font = string.Equals(f.FontName, DefaultFont, StringComparison.OrdinalIgnoreCase) ? null : f.FontName;
        var size = Math.Abs(f.FontSize - DefaultSize) < 0.01 ? 0 : f.FontSize;
        return new CellFormat(
            f.Bold, f.Italic, f.Underline != XLFontUnderlineValues.None, f.Strikethrough, font, size, color, fill,
            a.Horizontal switch
            {
                XLAlignmentHorizontalValues.Left => HAlign.Left,
                XLAlignmentHorizontalValues.Center or XLAlignmentHorizontalValues.CenterContinuous => HAlign.Center,
                XLAlignmentHorizontalValues.Right => HAlign.Right,
                _ => HAlign.General,
            },
            a.Vertical switch
            {
                XLAlignmentVerticalValues.Top => VAlign.Top,
                XLAlignmentVerticalValues.Center => VAlign.Center,
                _ => VAlign.Bottom,
            },
            a.WrapText, edges, thick, isNumber);
    }

    /// <summary>"RRGGBB" for a ClosedXML colour (theme colours resolved with their tint); null = automatic.</summary>
    private string? Hex(XLColor? c, bool font)
    {
        try
        {
            if (c is null || !c.HasValue) return null;
            System.Drawing.Color col;
            switch (c.ColorType)
            {
                case XLColorType.Indexed:
                    if (c.Indexed is 64 or 65) return null; // system foreground / background
                    col = c.Color;
                    break;
                case XLColorType.Theme:
                    col = _wb!.Theme.ResolveThemeColor(c.ThemeColor).Color;
                    var t = c.ThemeTint;
                    if (Math.Abs(t) > 0.001)
                    {
                        static int Tint(int v, double t) => (int)Math.Round(t < 0 ? v * (1 + t) : v + (255 - v) * t);
                        col = System.Drawing.Color.FromArgb(Tint(col.R, t), Tint(col.G, t), Tint(col.B, t));
                    }
                    break;
                default:
                    col = c.Color;
                    break;
            }
            if (col.A == 0) return null;
            var hex = $"{col.R:X2}{col.G:X2}{col.B:X2}";
            return font && hex == "000000" ? null : hex;
        }
        catch { return null; }
    }

    /// <summary>Re-reads one cell's format into the cache (and its row height).</summary>
    private void RefreshFormat(Sheet s, int r, int c, IXLCell? cell = null)
    {
        if (_csv is not null)
        {
            var num = r < _csv.Count && c < _csv[r].Count && _csv[r][c].Length > 0 &&
                      double.TryParse(_csv[r][c], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out _);
            if (num) s.Formats[(r, c)] = CellFormat.Default with { IsNumber = true }; else s.Formats.Remove((r, c));
            return;
        }
        cell ??= s.Ws!.Cell(r + 1, c + 1);
        var fmt = ReadFormat(cell);
        var hadWrap = s.Formats.TryGetValue((r, c), out var old) && old.Wrap;
        if (fmt == CellFormat.Default) s.Formats.Remove((r, c)); else s.Formats[(r, c)] = fmt;
        if (fmt.Wrap) s.WrapRows.Add(r);
        else if (hadWrap && !s.Formats.Any(kv => kv.Key.R == r && kv.Value.Wrap)) s.WrapRows.Remove(r);
    }

    /// <summary>Whether a row has a cell with wrapped text (shown taller to fit).</summary>
    public bool WrapsText(int sheet, int row) => _sheets[sheet].WrapRows.Contains(row);

    /// <summary>Taller rows for big fonts (unless the file sets the height).</summary>
    private void FitRowHeights(Sheet s, int row1, int row2)
    {
        if (s.Ws is not { } ws) return;
        for (var r = row1; r <= row2; r++)
        {
            double custom = 0;
            try { var h = ws.Row(r + 1).Height; if (Math.Abs(h - ws.RowHeight) > 0.1) custom = h * 96 / 72; } catch { /* default */ }
            var maxPt = DefaultSize;
            foreach (var ((fr, _), f) in s.Formats) if (fr == r && f.Size > maxPt) maxPt = f.Size;
            var needed = maxPt * 96 / 72 * 1.45;
            var height = Math.Max(custom, needed > DefaultRowHeight ? needed : 0);
            if (height > 0 && Math.Abs(height - DefaultRowHeight) > 0.5) s.RowHeights[r] = height; else s.RowHeights.Remove(r);
        }
    }

    // ───────────────────────── writing formats ─────────────────────────

    /// <summary>
    /// Applies a formatting change to a range and returns cells whose shown text changed (number formats).
    /// CSV files keep values only, so formatting them throws.
    /// </summary>
    public IReadOnlyList<(int Sheet, int Row, int Col, string Display)> Format(int sheet, CellRange range, FormatChange change)
    {
        RequireEditable();
        if (_csv is not null) throw new DocException("CSV files keep values only, so formatting can't be saved. Save as Excel to format cells.");
        var s = _sheets[sheet];
        range = Clamp(s, range.Normalized);
        var ws = s.Ws!;
        var xr = ws.Range(range.Row1 + 1, range.Col1 + 1, range.Row2 + 1, range.Col2 + 1);
        var st = xr.Style;
        if (change.Bold is { } bold) st.Font.Bold = bold;
        if (change.Italic is { } italic) st.Font.Italic = italic;
        if (change.Underline is { } u) st.Font.Underline = u ? XLFontUnderlineValues.Single : XLFontUnderlineValues.None;
        if (change.Strike is { } strike) st.Font.Strikethrough = strike;
        if (change.Font is { Length: > 0 } font) st.Font.FontName = font;
        if (change.Size is { } size and > 0) st.Font.FontSize = Math.Clamp(size, 1, 409);
        if (change.Color is { } color)
            st.Font.FontColor = color.Length == 0 ? XLColor.FromTheme(XLThemeColor.Text1) : XLColor.FromHtml("#" + color.TrimStart('#'));
        if (change.Fill is { } fill)
        {
            if (fill.Length == 0) st.Fill.PatternType = XLFillPatternValues.None;
            else
            {
                st.Fill.PatternType = XLFillPatternValues.Solid;
                st.Fill.BackgroundColor = XLColor.FromHtml("#" + fill.TrimStart('#'));
            }
        }
        if (change.HAlign is { } h)
            st.Alignment.Horizontal = h switch
            {
                HAlign.Left => XLAlignmentHorizontalValues.Left,
                HAlign.Center => XLAlignmentHorizontalValues.Center,
                HAlign.Right => XLAlignmentHorizontalValues.Right,
                _ => XLAlignmentHorizontalValues.General,
            };
        if (change.VAlign is { } v)
            st.Alignment.Vertical = v switch
            {
                VAlign.Top => XLAlignmentVerticalValues.Top,
                VAlign.Center => XLAlignmentVerticalValues.Center,
                _ => XLAlignmentVerticalValues.Bottom,
            };
        if (change.Wrap is { } wrap) st.Alignment.WrapText = wrap;
        if (change.Border is { } border) ApplyBorder(xr, border);
        if (change.Number is { } kind) ApplyNumberKind(xr, kind);
        if (change.Decimals is { } delta and not 0)
            foreach (var cell in xr.Cells())
                if (cell.DataType is XLDataType.Number) cell.Style.NumberFormat.Format = AdjustDecimals(FormatCode(cell), delta);

        var changed = new List<(int, int, int, string)>();
        foreach (var cell in xr.Cells())
        {
            int r = cell.Address.RowNumber - 1, c = cell.Address.ColumnNumber - 1;
            RefreshFormat(s, r, c, cell);
            if ((change.Number is not null || change.Decimals is not null) && !cell.IsEmpty())
            {
                var text = Display(cell, ColWidth(s, c));
                if (!Equals(s.Table.Rows[r][c] as string ?? "", text)) { changed.Add((sheet, r, c, text)); s.Table.Rows[r][c] = text; }
            }
        }
        if (change.Border is not null)
        {
            // Cells around the range may show a shared edge: refresh their cache too.
            foreach (var (r, c) in Around(s, range)) RefreshFormat(s, r, c);
        }
        if (change.Size is not null || change.Wrap is not null) FitRowHeights(s, range.Row1, range.Row2);
        Touch(s);
        return changed;
    }

    private static IEnumerable<(int R, int C)> Around(Sheet s, CellRange r)
    {
        for (var c = r.Col1; c <= r.Col2; c++)
        {
            if (r.Row1 > 0) yield return (r.Row1 - 1, c);
            if (r.Row2 + 1 < s.Table.Rows.Count) yield return (r.Row2 + 1, c);
        }
        for (var row = r.Row1; row <= r.Row2; row++)
        {
            if (r.Col1 > 0) yield return (row, r.Col1 - 1);
            if (r.Col2 + 1 < s.Table.Columns.Count) yield return (row, r.Col2 + 1);
        }
    }

    private static CellRange Clamp(Sheet s, CellRange r) => new(
        Math.Max(0, r.Row1), Math.Max(0, r.Col1),
        Math.Max(0, Math.Min(r.Row2, Math.Max(s.Table.Rows.Count, 1) - 1)), Math.Max(0, Math.Min(r.Col2, Math.Max(s.Table.Columns.Count, 1) - 1)));

    private static void ApplyBorder(IXLRange xr, BorderPreset preset)
    {
        var thin = XLBorderStyleValues.Thin;
        var black = XLColor.Black;
        switch (preset)
        {
            case BorderPreset.None:
                xr.Style.Border.OutsideBorder = XLBorderStyleValues.None;
                xr.Style.Border.InsideBorder = XLBorderStyleValues.None;
                break;
            case BorderPreset.All:
                xr.Style.Border.OutsideBorder = thin;
                xr.Style.Border.InsideBorder = thin;
                xr.Style.Border.OutsideBorderColor = black;
                xr.Style.Border.InsideBorderColor = black;
                break;
            case BorderPreset.Outside:
                xr.Style.Border.OutsideBorder = thin;
                xr.Style.Border.OutsideBorderColor = black;
                break;
            case BorderPreset.Thick:
                xr.Style.Border.OutsideBorder = XLBorderStyleValues.Medium;
                xr.Style.Border.OutsideBorderColor = black;
                break;
            case BorderPreset.Top:
                xr.FirstRow().Style.Border.TopBorder = thin;
                xr.FirstRow().Style.Border.TopBorderColor = black;
                break;
            case BorderPreset.Bottom:
                xr.LastRow().Style.Border.BottomBorder = thin;
                xr.LastRow().Style.Border.BottomBorderColor = black;
                break;
            case BorderPreset.Left:
                xr.FirstColumn().Style.Border.LeftBorder = thin;
                xr.FirstColumn().Style.Border.LeftBorderColor = black;
                break;
            case BorderPreset.Right:
                xr.LastColumn().Style.Border.RightBorder = thin;
                xr.LastColumn().Style.Border.RightBorderColor = black;
                break;
        }
    }

    private static void ApplyNumberKind(IXLRange xr, NumberKind kind)
    {
        var nf = xr.Style.NumberFormat;
        switch (kind)
        {
            case NumberKind.General: nf.NumberFormatId = 0; break;
            case NumberKind.Number: nf.Format = "#,##0.00"; break;
            case NumberKind.Currency:
            {
                var sym = CultureInfo.CurrentCulture.NumberFormat.CurrencySymbol.Replace("\"", "");
                nf.Format = $"\"{sym}\"#,##0.00;-\"{sym}\"#,##0.00";
                break;
            }
            case NumberKind.Percent: nf.NumberFormatId = 10; break;
            case NumberKind.Date: nf.NumberFormatId = 14; break;
            case NumberKind.Text: nf.NumberFormatId = 49; break;
        }
    }

    /// <summary>The number format of a cell as a format code ("0.00", "#,##0", …).</summary>
    private static string FormatCode(IXLCell cell)
    {
        var nf = cell.Style.NumberFormat;
        if (!string.IsNullOrEmpty(nf.Format)) return nf.Format;
        return nf.NumberFormatId switch
        {
            1 => "0", 2 => "0.00", 3 => "#,##0", 4 => "#,##0.00", 9 => "0%", 10 => "0.00%", 11 => "0.00E+00",
            37 => "#,##0;-#,##0", 38 => "#,##0;[Red]-#,##0", 39 => "#,##0.00;-#,##0.00", 40 => "#,##0.00;[Red]-#,##0.00",
            _ => GeneralCode(cell),
        };
    }

    /// <summary>"General" shown as a code with as many decimals as the value shows (1.25 → "0.00").</summary>
    private static string GeneralCode(IXLCell cell)
    {
        try
        {
            var v = cell.Value.GetNumber();
            var s = v.ToString("0.##########", CultureInfo.InvariantCulture);
            var dot = s.IndexOf('.');
            var dec = dot < 0 ? 0 : Math.Min(s.Length - dot - 1, 10);
            return dec == 0 ? "0" : "0." + new string('0', dec);
        }
        catch { return "0"; }
    }

    /// <summary>Adds or removes one decimal place in every section of a number format code.</summary>
    public static string AdjustDecimals(string code, int delta)
    {
        if (string.IsNullOrEmpty(code) || code.Equals("General", StringComparison.OrdinalIgnoreCase)) code = "0";
        var sections = SplitSections(code);
        for (var i = 0; i < sections.Count; i++) sections[i] = AdjustSection(sections[i], delta);
        return string.Join(";", sections);
    }

    private static List<string> SplitSections(string code)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        foreach (var ch in code)
        {
            if (ch == '"') quoted = !quoted;
            if (ch == ';' && !quoted) { list.Add(sb.ToString()); sb.Clear(); continue; }
            sb.Append(ch);
        }
        list.Add(sb.ToString());
        return list;
    }

    private static string AdjustSection(string s, int delta)
    {
        // Positions outside quotes / brackets.
        var free = new bool[s.Length];
        var quoted = false; var bracket = false;
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '"' && !bracket) { quoted = !quoted; continue; }
            if (!quoted && ch == '[') bracket = true;
            if (!quoted && !bracket) free[i] = true;
            if (!quoted && ch == ']') bracket = false;
        }
        var dot = -1;
        for (var i = 0; i < s.Length; i++) if (free[i] && s[i] == '.') { dot = i; break; }
        if (dot >= 0)
        {
            var end = dot + 1;
            while (end < s.Length && free[end] && s[end] is '0' or '#') end++;
            var zeros = end - dot - 1;
            if (delta > 0) return s.Insert(end, "0");
            if (zeros <= 1) return s.Remove(dot, zeros + 1);
            return s.Remove(end - 1, 1);
        }
        if (delta < 0) return s;
        var lastDigit = -1;
        for (var i = 0; i < s.Length; i++) if (free[i] && s[i] is '0' or '#') lastDigit = i;
        return lastDigit < 0 ? s : s.Insert(lastDigit + 1, ".0");
    }

    // ───────────────────────── merge ─────────────────────────

    /// <summary>Merges a range (optionally centring it, like "Merge &amp; Center"); an already merged range is unmerged.</summary>
    public IReadOnlyList<(int Sheet, int Row, int Col, string Display)> MergeOrUnmerge(int sheet, CellRange range, bool center = true)
    {
        RequireEditable();
        if (_csv is not null) throw new DocException("CSV files keep values only, so merged cells can't be saved.");
        var s = _sheets[sheet];
        range = Clamp(s, range.Normalized);
        var ws = s.Ws!;
        var hit = ws.MergedRanges.Where(m =>
        {
            var a = m.RangeAddress;
            return new CellRange(a.FirstAddress.RowNumber - 1, a.FirstAddress.ColumnNumber - 1, a.LastAddress.RowNumber - 1, a.LastAddress.ColumnNumber - 1).Intersects(range);
        }).ToList();
        var changed = new List<(int, int, int, string)>();
        if (hit.Count > 0)
        {
            foreach (var m in hit) m.Unmerge();
        }
        else if (!range.IsSingle)
        {
            // Excel keeps only the top-left value.
            for (var r = range.Row1; r <= range.Row2; r++)
                for (var c = range.Col1; c <= range.Col2; c++)
                {
                    if (r == range.Row1 && c == range.Col1) continue;
                    var cell = ws.Cell(r + 1, c + 1);
                    if (cell.IsEmpty()) continue;
                    cell.Clear(XLClearOptions.Contents);
                    s.Formulas.Remove((r, c));
                    changed.Add((sheet, r, c, ""));
                    s.Table.Rows[r][c] = "";
                }
            var xr = ws.Range(range.Row1 + 1, range.Col1 + 1, range.Row2 + 1, range.Col2 + 1);
            xr.Merge();
            if (center)
            {
                xr.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
                xr.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            }
        }
        s.Merges.Clear();
        foreach (var m in ws.MergedRanges)
        {
            var a = m.RangeAddress;
            s.Merges.Add(new CellRange(a.FirstAddress.RowNumber - 1, a.FirstAddress.ColumnNumber - 1, a.LastAddress.RowNumber - 1, a.LastAddress.ColumnNumber - 1));
        }
        for (var r = range.Row1; r <= range.Row2; r++)
            for (var c = range.Col1; c <= range.Col2; c++) RefreshFormat(s, r, c);
        Touch(s);
        if (changed.Count > 0) changed.AddRange(Recalculate(sheet, []).Where(x => changed.All(y => (y.Item2, y.Item3) != (x.Row, x.Col))));
        return changed;
    }
}
