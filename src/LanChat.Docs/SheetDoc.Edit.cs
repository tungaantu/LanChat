using System.Globalization;
using System.Text;
using ClosedXML.Excel;

namespace LanChat.Docs;

public sealed partial class SheetDoc
{
    // ───────────────────────── rows & columns ─────────────────────────

    /// <summary>Inserts <paramref name="count"/> empty rows above <paramref name="row"/>. Formulas below move with their cells.</summary>
    public void InsertRows(int sheet, int row, int count = 1)
    {
        RequireEditable();
        var s = _sheets[sheet];
        if (_csv is not null)
        {
            for (var i = 0; i < count; i++) if (row <= _csv.Count) _csv.Insert(row, []);
        }
        else s.Ws!.Row(row + 1).InsertRowsAbove(count);
        Restructure(sheet);
    }

    public void DeleteRows(int sheet, int row, int count = 1)
    {
        RequireEditable();
        var s = _sheets[sheet];
        if (_csv is not null)
        {
            if (row < _csv.Count) _csv.RemoveRange(row, Math.Min(count, _csv.Count - row));
        }
        else s.Ws!.Rows(row + 1, row + count).Delete();
        Restructure(sheet);
    }

    public void InsertColumns(int sheet, int col, int count = 1)
    {
        RequireEditable();
        var s = _sheets[sheet];
        if (_csv is not null)
        {
            foreach (var line in _csv)
                if (col < line.Count) line.InsertRange(col, Enumerable.Repeat("", count));
        }
        else s.Ws!.Column(col + 1).InsertColumnsBefore(count);
        Restructure(sheet);
    }

    public void DeleteColumns(int sheet, int col, int count = 1)
    {
        RequireEditable();
        var s = _sheets[sheet];
        if (_csv is not null)
        {
            foreach (var line in _csv)
                if (col < line.Count) line.RemoveRange(col, Math.Min(count, line.Count - col));
        }
        else s.Ws!.Columns(col + 1, col + count).Delete();
        Restructure(sheet);
    }

    /// <summary>After a structural change: recalculate and rebuild the sheet's grid table (a new <see cref="Sheet.Table"/>).</summary>
    private void Restructure(int sheet)
    {
        if (_wb is not null) { try { _wb.RecalculateAllFormulas(); } catch { /* Excel recalculates on open */ } }
        var s = _sheets[sheet];
        LoadSheet(s);
        Dirty = true;
        // Formulas on other sheets may point at the moved cells.
        for (var i = 0; i < _sheets.Count; i++)
        {
            if (i == sheet || _sheets[i].Ws is null) continue;
            var o = _sheets[i];
            foreach (var (r, c) in o.Formulas)
                if (r < o.Table.Rows.Count && c < o.Table.Columns.Count)
                {
                    var text = Display(o.Ws!.Cell(r + 1, c + 1), ColWidth(o, c));
                    if (!Equals(o.Table.Rows[r][c] as string ?? "", text)) o.Table.Rows[r][c] = text;
                }
        }
    }

    /// <summary>Sets a column's width in pixels (saved as Excel's character width).</summary>
    public void SetColumnWidth(int sheet, int col, double pixels)
    {
        var s = _sheets[sheet];
        if (col < 0 || col >= s.ColumnWidths.Length) return;
        pixels = Math.Clamp(pixels, 12, 900);
        if (Math.Abs(s.ColumnWidths[col] - pixels) < 0.5) return;
        s.ColumnWidths[col] = pixels;
        if (_csv is not null) return; // CSV has no widths
        // Numbers are rounded (General) or shown as "###" to fit their column: re-render the column's numbers.
        foreach (var cell in s.Ws!.Column(col + 1).CellsUsed(XLCellsUsedOptions.Contents))
        {
            var r = cell.Address.RowNumber - 1;
            if (r >= s.Table.Rows.Count || cell.DataType is not (XLDataType.Number or XLDataType.DateTime)) continue;
            var text = Display(cell, pixels);
            if (!Equals(s.Table.Rows[r][col] as string ?? "", text)) s.Table.Rows[r][col] = text;
        }
        if (ReadOnlyReason is not null) return; // read-only keeps the file as is
        s.Ws!.Column(col + 1).Width = Math.Max(0.5, (pixels - 5) / DigitPx);
        Dirty = true;
    }

    // ───────────────────────── clear ─────────────────────────

    /// <summary>Clears contents, formats or both; returns the cells whose shown text changed.</summary>
    public IReadOnlyList<(int Sheet, int Row, int Col, string Display)> Clear(int sheet, CellRange range, ClearKind kind = ClearKind.Contents)
    {
        RequireEditable();
        var s = _sheets[sheet];
        range = Clamp(s, range.Normalized);
        if (_csv is not null)
        {
            var rows = new List<IReadOnlyList<string>>();
            for (var r = range.Row1; r <= range.Row2; r++) rows.Add(Enumerable.Repeat("", range.Cols).ToList());
            return SetCells(sheet, range.Row1, range.Col1, rows);
        }
        var xr = s.Ws!.Range(range.Row1 + 1, range.Col1 + 1, range.Row2 + 1, range.Col2 + 1);
        var edited = new List<(int, int)>();
        if (kind is ClearKind.Contents or ClearKind.All)
        {
            foreach (var cell in xr.CellsUsed(XLCellsUsedOptions.Contents))
            {
                edited.Add((cell.Address.RowNumber - 1, cell.Address.ColumnNumber - 1));
                s.Formulas.Remove((cell.Address.RowNumber - 1, cell.Address.ColumnNumber - 1));
            }
            xr.Clear(XLClearOptions.Contents);
        }
        if (kind is ClearKind.Formats or ClearKind.All)
        {
            foreach (var cell in xr.CellsUsed(XLCellsUsedOptions.All)) edited.Add((cell.Address.RowNumber - 1, cell.Address.ColumnNumber - 1));
            xr.Clear(XLClearOptions.AllFormats);
            for (var r = range.Row1; r <= range.Row2; r++)
                for (var c = range.Col1; c <= range.Col2; c++) RefreshFormat(s, r, c);
            foreach (var (r, c) in Around(s, range)) RefreshFormat(s, r, c);
            FitRowHeights(s, range.Row1, range.Row2);
            Touch(s);
        }
        if (edited.Count == 0) return [];
        Dirty = true;
        return Recalculate(sheet, edited.Distinct().ToList());
    }

    // ───────────────────────── clipboard ─────────────────────────

    /// <summary>The shown text of a range as tab-separated lines (what Excel puts on the clipboard).</summary>
    public string CopyText(int sheet, CellRange range)
    {
        var s = _sheets[sheet];
        range = Clamp(s, range.Normalized);
        var sb = new StringBuilder();
        for (var r = range.Row1; r <= range.Row2; r++)
        {
            for (var c = range.Col1; c <= range.Col2; c++)
            {
                if (c > range.Col1) sb.Append('\t');
                var v = s.Table.Rows[r][c] as string ?? "";
                sb.Append(v.IndexOfAny(['\t', '\n', '"']) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v);
            }
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    /// <summary>Parses clipboard text (tab-separated, as Excel / Sheets copy it).</summary>
    public static List<IReadOnlyList<string>> ParseClipboard(string text)
    {
        if (text.EndsWith("\r\n")) text = text[..^2];
        else if (text.EndsWith('\n')) text = text[..^1];
        return ParseCsv(text, '\t').Select(r => (IReadOnlyList<string>)r).ToList();
    }

    /// <summary>
    /// Copies a range with its formulas and formats, like Excel's copy within a workbook (null for CSV files, which
    /// only have text). The block is kept in a scratch workbook at the same address, so it survives the source being
    /// cut or edited, and pasting it moves relative references by the distance pasted.
    /// </summary>
    public SheetClip? CopyClip(int sheet, CellRange range, bool cut = false)
    {
        var s = _sheets[sheet];
        if (_csv is not null || s.Ws is null) return null;
        range = Clamp(s, range.Normalized);
        var scratch = new XLWorkbook();
        try
        {
            var ws = scratch.AddWorksheet("Clip");
            var src = s.Ws.Range(range.Row1 + 1, range.Col1 + 1, range.Row2 + 1, range.Col2 + 1);
            src.CopyTo(ws.Cell(range.Row1 + 1, range.Col1 + 1));
            return new SheetClip(scratch, range, CopyText(sheet, range), cut);
        }
        catch
        {
            scratch.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Pastes a <see cref="CopyClip">copied block</see> at the top-left of <paramref name="target"/>. A target that is a
    /// whole number of blocks (e.g. one copied cell into a column of cells) is filled by repeating the block, like Excel.
    /// Returns the cells whose shown text changed and the range that was filled.
    /// </summary>
    public (IReadOnlyList<(int Sheet, int Row, int Col, string Display)> Changes, CellRange Filled) PasteClip(int sheet, CellRange target, SheetClip clip)
    {
        RequireEditable();
        var s = _sheets[sheet];
        target = target.Normalized;
        var block = clip.Range;
        int down = target.Rows % block.Rows == 0 ? target.Rows / block.Rows : 1, across = target.Cols % block.Cols == 0 ? target.Cols / block.Cols : 1;
        if (clip.Cut) down = across = 1;
        var scratch = clip.Workbook.Worksheet(1);
        var src = scratch.Range(block.Row1 + 1, block.Col1 + 1, block.Row2 + 1, block.Col2 + 1);
        var touched = new List<(int, int)>();
        for (var i = 0; i < down; i++)
            for (var j = 0; j < across; j++)
            {
                int r0 = target.Row1 + i * block.Rows, c0 = target.Col1 + j * block.Cols;
                if (r0 + block.Rows > MaxRows || c0 + block.Cols > MaxCols) continue;
                try
                {
                    src.CopyTo(s.Ws!.Cell(r0 + 1, c0 + 1));
                    // Moved formulas keep their references (Excel's cut and paste); copied ones are shifted by CopyTo.
                    if (clip.Cut)
                        foreach (var from in src.CellsUsed(XLCellsUsedOptions.Contents).Where(x => x.HasFormula))
                            s.Ws.Cell(from.Address.RowNumber - block.Row1 + r0, from.Address.ColumnNumber - block.Col1 + c0).FormulaA1 = from.FormulaA1;
                }
                catch (Exception ex) { throw new DocException("Could not paste there: " + ex.Message, ex); }
                for (var r = r0; r < r0 + block.Rows; r++)
                    for (var c = c0; c < c0 + block.Cols; c++) touched.Add((r, c));
            }
        var filled = new CellRange(target.Row1, target.Col1, target.Row1 + down * block.Rows - 1, target.Col1 + across * block.Cols - 1);
        if (touched.Count == 0) return ([], filled);
        EnsureTableSize(s, filled.Row2 + 1, filled.Col2 + 1);
        foreach (var (r, c) in touched)
        {
            if (s.Ws!.Cell(r + 1, c + 1).HasFormula) s.Formulas.Add((r, c)); else s.Formulas.Remove((r, c));
            RefreshFormat(s, r, c);
        }
        foreach (var (r, c) in Around(s, filled)) RefreshFormat(s, r, c);
        s.Merges.Clear();
        foreach (var m in s.Ws!.MergedRanges)
        {
            var a = m.RangeAddress;
            s.Merges.Add(new CellRange(a.FirstAddress.RowNumber - 1, a.FirstAddress.ColumnNumber - 1, a.LastAddress.RowNumber - 1, a.LastAddress.ColumnNumber - 1));
        }
        FitRowHeights(s, filled.Row1, filled.Row2);
        Touch(s);
        return (Recalculate(sheet, touched), filled);
    }

    // ───────────────────────── sort ─────────────────────────

    /// <summary>
    /// Sorts rows by one column. A single selected cell sorts the block of data around it (Excel's "current region");
    /// a first row that looks like headers stays on top. Returns the range that was sorted.
    /// </summary>
    public CellRange Sort(int sheet, CellRange range, int keyCol, bool descending)
    {
        RequireEditable();
        var s = _sheets[sheet];
        range = range.Normalized;
        if (range.IsSingle || range.Cols == 1 && range.Rows == 1) range = CurrentRegion(sheet, range.Row1, range.Col1);
        else if (range.Cols == 1) range = CurrentRegion(sheet, range.Row1, range.Col1) is var reg && reg.Rows >= range.Rows ? reg : range;
        range = Clamp(s, range);
        if (HasHeader(sheet, range) && range.Rows > 1) range = range with { Row1 = range.Row1 + 1 };
        if (range.Rows < 2) return range;
        keyCol = Math.Clamp(keyCol, range.Col1, range.Col2);

        if (_csv is not null)
        {
            while (_csv.Count <= range.Row2) _csv.Add([]);
            var block = _csv.GetRange(range.Row1, range.Rows);
            string Key(List<string> r) => keyCol < r.Count ? r[keyCol] : "";
            var sorted = (descending ? block.OrderByDescending(Key, CellComparer.Instance) : block.OrderBy(Key, CellComparer.Instance)).ToList();
            for (var i = 0; i < sorted.Count; i++) _csv[range.Row1 + i] = sorted[i];
        }
        else
        {
            try
            {
                s.Ws!.Range(range.Row1 + 1, range.Col1 + 1, range.Row2 + 1, range.Col2 + 1)
                    .Sort(keyCol - range.Col1 + 1, descending ? XLSortOrder.Descending : XLSortOrder.Ascending, false, true);
            }
            catch (Exception ex) { throw new DocException("This range can't be sorted (" + ex.Message + ")", ex); }
        }
        Restructure(sheet);
        return range;
    }

    /// <summary>The block of non-empty cells around (row, col), bounded by empty rows / columns.</summary>
    public CellRange CurrentRegion(int sheet, int row, int col)
    {
        var t = _sheets[sheet].Table;
        bool Filled(int r, int c) => r >= 0 && c >= 0 && r < t.Rows.Count && c < t.Columns.Count && (t.Rows[r][c] as string ?? "").Length > 0;
        bool RowHas(int r, int c1, int c2) { for (var c = c1; c <= c2; c++) if (Filled(r, c)) return true; return false; }
        bool ColHas(int c, int r1, int r2) { for (var r = r1; r <= r2; r++) if (Filled(r, c)) return true; return false; }
        int r1 = row, r2 = row, c1 = col, c2 = col;
        for (var grew = true; grew;)
        {
            grew = false;
            if (r1 > 0 && RowHas(r1 - 1, Math.Max(0, c1 - 1), c2 + 1)) { r1--; grew = true; }
            if (r2 + 1 < t.Rows.Count && RowHas(r2 + 1, Math.Max(0, c1 - 1), c2 + 1)) { r2++; grew = true; }
            if (c1 > 0 && ColHas(c1 - 1, Math.Max(0, r1 - 1), r2 + 1)) { c1--; grew = true; }
            if (c2 + 1 < t.Columns.Count && ColHas(c2 + 1, Math.Max(0, r1 - 1), r2 + 1)) { c2++; grew = true; }
        }
        return new CellRange(r1, c1, r2, c2);
    }

    /// <summary>Whether the first row of a block looks like column headers (bold, or text above numbers / dates).</summary>
    private bool HasHeader(int sheet, CellRange range)
    {
        if (range.Rows < 2) return false;
        var s = _sheets[sheet];
        var anyText = false; var typed = false;
        for (var c = range.Col1; c <= range.Col2; c++)
        {
            var f0 = GetFormat(sheet, range.Row1, c);
            var v0 = s.Table.Rows[range.Row1][c] as string ?? "";
            if (v0.Length == 0) continue;
            if (_csv is null && f0.Bold) return true;
            if (f0.IsNumber) return false;
            anyText = true;
            if (GetFormat(sheet, range.Row1 + 1, c).IsNumber) typed = true;
        }
        return anyText && typed;
    }

    /// <summary>Numbers before text, numbers by value, text A→Z ignoring case; blanks always last when ascending.</summary>
    private sealed class CellComparer : IComparer<string>
    {
        public static readonly CellComparer Instance = new();
        public int Compare(string? a, string? b)
        {
            a ??= ""; b ??= "";
            if (a.Length == 0 || b.Length == 0) return a.Length == 0 ? (b.Length == 0 ? 0 : 1) : -1;
            var na = double.TryParse(a, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var x);
            var nb = double.TryParse(b, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var y);
            if (na && nb) return x.CompareTo(y);
            if (na != nb) return na ? -1 : 1;
            return string.Compare(a, b, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase);
        }
    }

    // ───────────────────────── find & replace ─────────────────────────

    /// <summary>Finds the next cell (after <paramref name="fromRow"/>/<paramref name="fromCol"/>, row by row, wrapping) whose shown text or formula matches.</summary>
    public (int Row, int Col)? Find(int sheet, string text, int fromRow, int fromCol, bool matchCase = false, bool wholeCell = false, bool backwards = false)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var t = _sheets[sheet].Table;
        int rows = t.Rows.Count, cols = t.Columns.Count, total = rows * cols;
        if (total == 0) return null;
        var start = Math.Clamp(fromRow, 0, rows - 1) * cols + Math.Clamp(fromCol, 0, cols - 1);
        for (var i = 1; i <= total; i++)
        {
            var k = ((backwards ? start - i : start + i) % total + total) % total;
            int r = k / cols, c = k % cols;
            if (Matches(t.Rows[r][c] as string ?? "", text, matchCase, wholeCell)) return (r, c);
        }
        return null;
    }

    private static bool Matches(string value, string text, bool matchCase, bool whole)
    {
        if (value.Length == 0) return false;
        var cmp = matchCase ? StringComparison.CurrentCulture : StringComparison.CurrentCultureIgnoreCase;
        return whole ? string.Equals(value.Trim(), text.Trim(), cmp) : value.Contains(text, cmp);
    }

    /// <summary>Replaces text in one cell's input (formulas are left alone). Returns the changed cells.</summary>
    public IReadOnlyList<(int Sheet, int Row, int Col, string Display)> Replace(int sheet, int row, int col, string find, string replacement, bool matchCase = false, bool wholeCell = false)
    {
        var input = GetInput(sheet, row, col);
        if (input.StartsWith('=') || !Matches(input, find, matchCase, wholeCell)) return [];
        var next = wholeCell ? replacement : ReplaceText(input, find, replacement, matchCase);
        return SetCell(sheet, row, col, next);
    }

    /// <summary>Replaces in every matching cell of a sheet; returns how many cells changed and the changed cells.</summary>
    public (int Count, IReadOnlyList<(int Sheet, int Row, int Col, string Display)> Changed) ReplaceAll(int sheet, string find, string replacement, bool matchCase = false, bool wholeCell = false)
    {
        RequireEditable();
        if (string.IsNullOrEmpty(find)) return (0, []);
        var s = _sheets[sheet];
        var t = s.Table;
        var edits = new List<(int R, int C, string Input)>();
        for (var r = 0; r < t.Rows.Count; r++)
            for (var c = 0; c < t.Columns.Count; c++)
            {
                if ((t.Rows[r][c] as string ?? "").Length == 0) continue;
                var input = GetInput(sheet, r, c);
                if (input.StartsWith('=') || !Matches(input, find, matchCase, wholeCell)) continue;
                edits.Add((r, c, wholeCell ? replacement : ReplaceText(input, find, replacement, matchCase)));
            }
        if (edits.Count == 0) return (0, []);
        var touched = new List<(int, int)>();
        foreach (var (r, c, v) in edits)
        {
            if (_csv is not null) SetCsv(r, c, v);
            else ApplyInput(s, r, c, v);
            touched.Add((r, c));
        }
        Dirty = true;
        if (_csv is not null) return (edits.Count, edits.Select(e => (sheet, e.R, e.C, e.Input)).ToList());
        return (edits.Count, Recalculate(sheet, touched));
    }

    private static string ReplaceText(string input, string find, string replacement, bool matchCase) =>
        input.Replace(find, replacement, matchCase ? StringComparison.CurrentCulture : StringComparison.CurrentCultureIgnoreCase);

    // ───────────────────────── formulas helpers ─────────────────────────

    /// <summary>
    /// Where a function button puts its formula and what it writes, like Excel's AutoSum:
    /// a selected block of numbers gets the result in the cell below it (or to the right for a row);
    /// a single cell sums the numbers directly above it (or to its left).
    /// </summary>
    public (int Row, int Col, string Formula) SuggestFunction(int sheet, CellRange range, string function)
    {
        var s = _sheets[sheet];
        range = range.Normalized;
        var f = function.ToUpperInvariant();
        bool Num(int r, int c) => r >= 0 && c >= 0 && r < s.Table.Rows.Count && c < s.Table.Columns.Count
                                  && (GetFormat(sheet, r, c).IsNumber || IsNumberText(s.Table.Rows[r][c] as string));
        if (!range.IsSingle)
        {
            if (range.Cols == 1 || range.Rows > 1 && range.Cols > 1)
                return (range.Row2 + 1, range.Col1, $"={f}({SheetDocAddr(range with { Col2 = range.Col1 })})");
            return (range.Row1, range.Col2 + 1, $"={f}({SheetDocAddr(range)})");
        }
        int row = range.Row1, col = range.Col1;
        var up = row - 1;
        while (up >= 0 && Num(up, col)) up--;
        if (up < row - 1) return (row, col, $"={f}({SheetDocAddr(new CellRange(up + 1, col, row - 1, col))})");
        var left = col - 1;
        while (left >= 0 && Num(row, left)) left--;
        if (left < col - 1) return (row, col, $"={f}({SheetDocAddr(new CellRange(row, left + 1, row, col - 1))})");
        return (row, col, $"={f}()");
    }

    private static string SheetDocAddr(CellRange r) => r.IsSingle ? r.Address + ":" + r.Address : r.Address;

    private static bool IsNumberText(string? s) =>
        !string.IsNullOrWhiteSpace(s) && double.TryParse(s.Trim().TrimStart('$', '₹').TrimEnd('%'), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out _);

    // ───────────────────────── sheets ─────────────────────────

    public bool CanManageSheets => _csv is null && ReadOnlyReason is null;

    /// <summary>Adds an empty sheet after <paramref name="after"/> and returns its index.</summary>
    public int AddSheet(int after, string? name = null)
    {
        RequireEditable();
        if (_csv is not null) throw new DocException("A CSV file has a single sheet. Save as Excel to add sheets.");
        name = UniqueSheetName(string.IsNullOrWhiteSpace(name) ? "Sheet" + (_sheets.Count + 1) : name.Trim());
        var pos = Math.Clamp(after + 1, 0, _sheets.Count);
        var ws = _wb!.Worksheets.Add(name, pos + 1);
        var sheet = new Sheet { Ws = ws };
        LoadSheet(sheet);
        _sheets.Insert(pos, sheet);
        Dirty = true;
        return pos;
    }

    public void RenameSheet(int sheet, string name)
    {
        RequireEditable();
        if (_csv is not null) throw new DocException("A CSV file's sheet is named after the file.");
        name = name.Trim();
        var s = _sheets[sheet];
        if (name.Length == 0 || name == s.Ws!.Name) return;
        if (name.Length > 31 || name.IndexOfAny([':', '\\', '/', '?', '*', '[', ']']) >= 0)
            throw new DocException("Sheet names can have up to 31 characters and can't contain : \\ / ? * [ ]");
        if (_sheets.Any(o => o != s && string.Equals(o.Ws!.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new DocException($"There is already a sheet called \"{name}\".");
        s.Ws.Name = name;
        s.Name = s.Ws.Visibility == XLWorksheetVisibility.Visible ? name : name + " (hidden)";
        Dirty = true;
    }

    public void DeleteSheet(int sheet)
    {
        RequireEditable();
        if (_csv is not null || _sheets.Count <= 1) throw new DocException("A workbook needs at least one sheet.");
        var s = _sheets[sheet];
        s.Ws!.Delete();
        _sheets.RemoveAt(sheet);
        try { _wb!.RecalculateAllFormulas(); } catch { /* references to the sheet become #REF! in Excel */ }
        Dirty = true;
    }

    private string UniqueSheetName(string name)
    {
        if (name.Length > 31) name = name[..31];
        var taken = _sheets.Select(s => s.Ws?.Name ?? s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!taken.Contains(name)) return name;
        for (var i = 2; ; i++)
        {
            var n = $"{(name.Length > 27 ? name[..27] : name)} ({i})";
            if (!taken.Contains(n)) return n;
        }
    }

    // ───────────────────────── printing helpers ─────────────────────────

    /// <summary>The used area of a sheet (cells with content, fill or borders), for printing.</summary>
    public (int Rows, int Cols) UsedSize(int sheet)
    {
        var s = _sheets[sheet];
        int rows = 0, cols = 0;
        var t = s.Table;
        for (var r = 0; r < t.Rows.Count; r++)
            for (var c = 0; c < t.Columns.Count; c++)
                if ((t.Rows[r][c] as string ?? "").Length > 0) { rows = Math.Max(rows, r + 1); cols = Math.Max(cols, c + 1); }
        foreach (var ((r, c), f) in s.Formats)
            if (f.Fill is not null || f.Borders != Edges.None) { rows = Math.Max(rows, r + 1); cols = Math.Max(cols, c + 1); }
        return (Math.Min(rows, t.Rows.Count), Math.Min(cols, t.Columns.Count));
    }

    /// <summary>The shown text of a cell from the grid table.</summary>
    public string Text(int sheet, int row, int col)
    {
        var t = _sheets[sheet].Table;
        return row < t.Rows.Count && col < t.Columns.Count ? t.Rows[row][col] as string ?? "" : "";
    }
}
