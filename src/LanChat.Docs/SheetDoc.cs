using System.Data;
using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;

namespace LanChat.Docs;

/// <summary>
/// A workbook (.xlsx via ClosedXML) or a CSV/TSV file shown as editable grids.
/// The whole workbook stays loaded, so formatting, formulas, other sheets and anything outside the shown
/// area are written back untouched; only what the user changes is rewritten. Workbooks with parts ClosedXML
/// cannot round-trip (charts, pivot tables, macros) are opened read-only, with a pointer to Excel.
/// <para>Formatting, structure (insert/delete/sort), find &amp; replace and sheet management live in the
/// partial files SheetDoc.Format.cs and SheetDoc.Edit.cs.</para>
/// </summary>
public sealed partial class SheetDoc : IDisposable
{
    public const int MaxRows = 50_000, MaxCols = 300, ExtraRows = 60, ExtraCols = 8;
    public const double DefaultRowHeight = 22, DefaultColumnWidth = 64;

    public sealed class Sheet
    {
        public string Name { get; internal set; } = "";
        public DataTable Table { get; internal set; } = new();
        /// <summary>The sheet is bigger than what is shown (rows past <see cref="MaxRows"/> are kept but not shown).</summary>
        public bool Truncated { get; internal set; }
        /// <summary>Bumped whenever formats or structure change (the grid re-reads formats when it changes).</summary>
        public int Version { get; internal set; }
        /// <summary>Width of every shown column in pixels (Excel's width in characters × 7 + 5).</summary>
        public double[] ColumnWidths { get; internal set; } = [];
        internal IXLWorksheet? Ws { get; set; }
        internal HashSet<(int R, int C)> Formulas { get; } = [];
        internal Dictionary<(int R, int C), CellFormat> Formats { get; } = [];
        internal Dictionary<int, double> RowHeights { get; } = [];
        /// <summary>Rows with a wrapped-text cell (the grid lets them grow to fit).</summary>
        internal HashSet<int> WrapRows { get; } = [];
        internal List<CellRange> Merges { get; } = [];
    }

    private readonly List<Sheet> _sheets = [];
    private readonly List<string> _notes = [];
    private XLWorkbook? _wb;
    private MemoryStream? _source;
    private List<List<string>>? _csv;
    private char _delimiter = ',';
    private TextDoc? _csvText;

    public IReadOnlyList<Sheet> Sheets => _sheets;
    /// <summary>Why the in-app editor is read-only for this file (null = editable).</summary>
    public string? ReadOnlyReason { get; private set; }
    public IReadOnlyList<string> Notes => _notes;
    public bool Dirty { get; private set; }
    public bool IsCsv => _csv is not null;
    /// <summary>The workbook's default font (cells without their own font use it).</summary>
    public string DefaultFont { get; private set; } = "Calibri";
    public double DefaultSize { get; private set; } = 11;

    private SheetDoc() { }

    public static SheetDoc Load(string path)
    {
        var doc = new SheetDoc();
        if (DocTypes.Detect(path) == DocKind.Csv) doc.LoadCsv(path);
        else doc.LoadWorkbook(path);
        return doc;
    }

    public static string ColumnName(int col)
    {
        var s = "";
        for (var n = col + 1; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s;
        return s;
    }

    private static DataTable NewTable(int rows, int cols)
    {
        var t = new DataTable();
        for (var c = 0; c < cols; c++) t.Columns.Add(ColumnName(c), typeof(string));
        t.BeginLoadData();
        for (var r = 0; r < rows; r++) t.Rows.Add(t.NewRow());
        t.EndLoadData();
        return t;
    }

    private void Touch(Sheet s) { s.Version++; Dirty = true; }

    private void RequireEditable()
    {
        if (ReadOnlyReason is not null) throw new InvalidOperationException(ReadOnlyReason);
    }

    // ───────────────────────── workbook ─────────────────────────

    private void LoadWorkbook(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var parts = new List<string>();
        try
        {
            using var pkg = SpreadsheetDocument.Open(new MemoryStream(bytes, false), false);
            var wbp = pkg.WorkbookPart ?? throw new DocException("This is not a valid Excel workbook.");
            if (wbp.VbaProjectPart is not null) parts.Add("macros");
            if (wbp.ChartsheetParts.Any() || wbp.WorksheetParts.Any(w => w.DrawingsPart?.ChartParts.Any() == true)) parts.Add("charts");
            if (wbp.PivotTableCacheDefinitionParts.Any() || wbp.WorksheetParts.Any(w => w.PivotTableParts.Any())) parts.Add("pivot tables");
            if (wbp.ExternalWorkbookParts.Any()) _notes.Add("Links to other workbooks show their last saved values.");
        }
        catch (DocException) { throw; }
        catch (Exception ex)
        {
            throw new DocException(bytes is [0xD0, 0xCF, ..]
                ? "This workbook is password-protected or in the old .xls format. Open it in Excel."
                : "This workbook could not be read (" + ex.Message + ")", ex);
        }
        if (parts.Count > 0)
            ReadOnlyReason = $"This workbook has {string.Join(", ", parts)}. To keep them, edit it in Excel; here it is view-only.";

        try
        {
            _source = new MemoryStream(bytes, false);
            _wb = new XLWorkbook(_source);
        }
        catch (Exception ex) { throw new DocException("This workbook could not be read (" + ex.Message + ")", ex); }

        try
        {
            DefaultFont = _wb.Style.Font.FontName is { Length: > 0 } f ? f : "Calibri";
            DefaultSize = _wb.Style.Font.FontSize > 0 ? _wb.Style.Font.FontSize : 11;
        }
        catch { /* keep Calibri 11 */ }
        DigitPx = MeasureDigit(DefaultFont, DefaultSize);

        foreach (var ws in _wb.Worksheets)
        {
            var sheet = new Sheet { Ws = ws };
            LoadSheet(sheet);
            _sheets.Add(sheet);
            if (sheet.Truncated)
                _notes.Add($"\"{ws.Name}\" is large: the first {sheet.Table.Rows.Count:N0} rows and {sheet.Table.Columns.Count} columns are shown; the rest is kept as is.");
        }
    }

    /// <summary>(Re)builds a sheet's grid table, formula set and format cache from the worksheet.</summary>
    private void LoadSheet(Sheet sheet)
    {
        if (_csv is not null) { LoadCsvSheet(sheet); return; }
        var ws = sheet.Ws!;
        sheet.Name = ws.Visibility == XLWorksheetVisibility.Visible ? ws.Name : ws.Name + " (hidden)";
        var last = ws.LastCellUsed(XLCellsUsedOptions.Contents);
        var usedRows = last?.Address.RowNumber ?? 0;
        var usedCols = last is null ? 0 : ws.LastColumnUsed(XLCellsUsedOptions.Contents)?.ColumnNumber() ?? 0;
        var truncated = usedRows > MaxRows || usedCols > MaxCols;
        var rows = Math.Min(usedRows, MaxRows) + (truncated ? 0 : ExtraRows);
        var cols = Math.Min(usedCols, MaxCols) + (truncated ? 0 : ExtraCols);
        var table = NewTable(rows, cols);
        sheet.Truncated = truncated;
        sheet.Formulas.Clear();
        sheet.Formats.Clear();
        sheet.RowHeights.Clear();
        sheet.Merges.Clear();
        sheet.WrapRows.Clear();

        var widths = new double[cols];
        for (var c = 0; c < cols; c++)
        {
            double w;
            try { w = ws.Column(c + 1).Width; } catch { w = 8.43; }
            widths[c] = Math.Clamp(Math.Round(w * DigitPx + 5), 12, 900);
        }
        sheet.ColumnWidths = widths;

        table.BeginLoadData();
        foreach (var cell in ws.CellsUsed(XLCellsUsedOptions.Contents))
        {
            int r = cell.Address.RowNumber - 1, c = cell.Address.ColumnNumber - 1;
            if (r >= rows || c >= cols) continue;
            if (cell.HasFormula) sheet.Formulas.Add((r, c));
            table.Rows[r][c] = Display(cell, widths[c]);
        }
        table.EndLoadData();
        table.AcceptChanges();

        // Formats: only cells that exist (have a value or their own style); empty cells are never created just to read a style.
        foreach (var cell in ws.CellsUsed(XLCellsUsedOptions.All))
        {
            int r = cell.Address.RowNumber - 1, c = cell.Address.ColumnNumber - 1;
            if (r >= rows || c >= cols) continue;
            var fmt = ReadFormat(cell);
            if (fmt != CellFormat.Default) sheet.Formats[(r, c)] = fmt;
            if (fmt.Wrap) sheet.WrapRows.Add(r);
        }
        foreach (var m in ws.MergedRanges)
        {
            var a = m.RangeAddress;
            sheet.Merges.Add(new CellRange(a.FirstAddress.RowNumber - 1, a.FirstAddress.ColumnNumber - 1, a.LastAddress.RowNumber - 1, a.LastAddress.ColumnNumber - 1));
        }
        try
        {
            foreach (var row in ws.RowsUsed(XLCellsUsedOptions.All))
            {
                var r = row.RowNumber() - 1;
                if (r >= rows) break;
                if (Math.Abs(row.Height - ws.RowHeight) > 0.1) sheet.RowHeights[r] = Math.Clamp(row.Height * 96 / 72, 6, 400);
            }
        }
        catch { /* default heights */ }
        // Like Excel, a row without a height of its own grows to fit its biggest font (e.g. a 16 pt title).
        foreach (var g in sheet.Formats.Where(kv => kv.Value.Size > DefaultSize).GroupBy(kv => kv.Key.R))
        {
            if (sheet.RowHeights.ContainsKey(g.Key)) continue;
            var needed = g.Max(kv => kv.Value.Size) * 96 / 72 * 1.45;
            if (needed > DefaultRowHeight + 0.5) sheet.RowHeights[g.Key] = needed;
        }
        sheet.Table = table;
        sheet.Version++;
    }

    /// <summary>
    /// The text a cell shows in a column <paramref name="colPixels"/> wide (0 = any width). Like Excel, numbers in the
    /// General format are rounded to fit the column, and numbers or dates that still do not fit show as "###".
    /// </summary>
    private string Display(IXLCell cell, double colPixels = 0)
    {
        string text;
        try { text = cell.GetFormattedString(); }
        catch
        {
            try { text = cell.CachedValue.ToString(CultureInfo.CurrentCulture); }
            catch { return ""; }
        }
        try
        {
            if (cell.DataType is not (XLDataType.Number or XLDataType.DateTime)) return text;
            var size = cell.Style.Font.FontSize is > 0 and var fs ? fs : DefaultSize;
            // Excel's column width unit is one digit of the default font (7 px for Calibri 11) plus 5 px of padding.
            var chars = colPixels > 0 ? (colPixels - 5) / DigitPx * DefaultSize / size : 11;
            if (cell.DataType == XLDataType.Number && IsGeneral(cell))
                return GeneralNumber(cell.GetDouble(), (int)Math.Floor(Math.Min(11, chars)));
            return colPixels > 0 && DigitWidths(text) > chars + 0.05 ? new string('#', Math.Max(1, (int)chars)) : text;
        }
        catch { return text; }
    }

    private double ColWidth(Sheet s, int c) => c < s.ColumnWidths.Length ? s.ColumnWidths[c] : DefaultColumnPixels;

    /// <summary>
    /// Width in pixels of a digit in the workbook's default font: Excel measures column widths in these digits
    /// (plus 5 pixels of padding), so a column holds the same numbers here as in Excel.
    /// </summary>
    public double DigitPx { get; private set; } = 7;

    /// <summary>Width in pixels of a column that has no width of its own.</summary>
    public double DefaultColumnPixels => _csv is not null || _sheets.Count == 0 || _sheets[0].Ws is not { } ws
        ? DefaultColumnWidth
        : Math.Round(ws.ColumnWidth * DigitPx + 5);

    private static double MeasureDigit(string font, double sizePt)
    {
        var fallback = 7 * sizePt / 11;
        try
        {
            if (!new System.Windows.Media.Typeface(font).TryGetGlyphTypeface(out var g)) return fallback;
            double max = 0;
            foreach (var ch in "0123456789")
                if (g.CharacterToGlyphMap.TryGetValue(ch, out var glyph)) max = Math.Max(max, g.AdvanceWidths[glyph]);
            return max > 0 ? max * sizePt * 96 / 72 : fallback;
        }
        catch { return fallback; }
    }

    /// <summary>Roughly how many digit widths a piece of text takes (separators and spaces are about half a digit).</summary>
    internal static double DigitWidths(string text)
    {
        double w = 0;
        foreach (var ch in text)
            w += ch switch { '.' or ',' or ':' or ';' or ' ' or '\u00A0' or '\u202F' or '\'' => 0.5, '-' or '(' or ')' or '/' => 0.65, '%' => 1.3, _ when char.IsUpper(ch) => 1.15, _ => 1 };
        return w;
    }

    /// <summary>
    /// A number as Excel's General format shows it in <paramref name="chars"/> characters (at most 11): decimals are
    /// rounded away until it fits, scientific notation is used when that keeps more of the number, and "#" when
    /// nothing fits.
    /// </summary>
    public static string GeneralNumber(double v, int chars)
    {
        var ci = CultureInfo.CurrentCulture;
        chars = Math.Clamp(chars, 1, 11);
        if (double.IsNaN(v) || double.IsInfinity(v)) return v.ToString(ci);
        if (v == 0) return "0";
        string? plain = null;
        for (var d = Math.Min(15, chars); d >= 0; d--)
        {
            var t = Math.Round(v, d).ToString("F" + d, ci);
            if (d > 0) t = t.TrimEnd('0').TrimEnd(ci.NumberFormat.NumberDecimalSeparator.ToCharArray());
            if (t.Length <= chars) { plain = t; break; }
        }
        string? sci = null;
        for (var d = Math.Min(14, chars); d >= 0; d--)
        {
            var t = v.ToString((d > 0 ? "0." + new string('#', d) : "0") + "E+00", ci);
            if (t.Length <= chars) { sci = t; break; }
        }
        if (plain is null) return sci ?? new string('#', chars);
        if (sci is null) return plain;
        // The plain number unless it loses digits that scientific notation keeps (tiny numbers such as 0.0000012345).
        static int Significant(string t) => t.Split('E')[0].Where(char.IsDigit).SkipWhile(ch => ch == '0').Count();
        return Significant(plain) >= Significant(sci) ? plain : sci;
    }

    /// <summary>The text a cell shows (formatted value; for formulas, the result).</summary>
    public string DisplayOf(int sheet, int row, int col)
    {
        if (_csv is not null) return row < _csv.Count && col < _csv[row].Count ? _csv[row][col] : "";
        var ws = _sheets[sheet].Ws!;
        return ws.Cell(row + 1, col + 1) is { } c && !c.IsEmpty() ? Display(c, ColWidth(_sheets[sheet], col)) : "";
    }

    /// <summary>What the user edits for a cell: the formula ("=SUM(A1:A3)") or the plain value.</summary>
    public string GetInput(int sheet, int row, int col)
    {
        var s = _sheets[sheet];
        if (_csv is not null) return row < _csv.Count && col < _csv[row].Count ? _csv[row][col] : "";
        var cell = s.Ws!.Cell(row + 1, col + 1);
        if (cell.HasFormula) return "=" + cell.FormulaA1;
        var v = cell.Value;
        return v.Type switch
        {
            XLDataType.Blank => "",
            XLDataType.Number => v.GetNumber().ToString("G15", CultureInfo.CurrentCulture),
            XLDataType.Boolean => v.GetBoolean() ? "TRUE" : "FALSE",
            XLDataType.DateTime => v.GetDateTime() is var d && d.TimeOfDay == TimeSpan.Zero
                ? d.ToString("d", CultureInfo.CurrentCulture) : v.GetDateTime().ToString("g", CultureInfo.CurrentCulture),
            XLDataType.TimeSpan => v.GetTimeSpan().ToString(),
            _ => v.ToString(CultureInfo.CurrentCulture),
        };
    }

    /// <summary>Applies an edit and returns every cell whose shown text changed (the cell itself and dependent formulas).</summary>
    public IReadOnlyList<(int Sheet, int Row, int Col, string Display)> SetCell(int sheet, int row, int col, string? input)
    {
        RequireEditable();
        input ??= "";
        if (_csv is not null)
        {
            if (!SetCsv(row, col, input)) return [];
            Dirty = true;
            return [(sheet, row, col, input)];
        }
        if (GetInput(sheet, row, col) == input) return [];
        ApplyInput(_sheets[sheet], row, col, input);
        Dirty = true;
        return Recalculate(sheet, [(row, col)]);
    }

    /// <summary>Pastes a block of values / formulas at (<paramref name="row"/>, <paramref name="col"/>) and recalculates once.</summary>
    public IReadOnlyList<(int Sheet, int Row, int Col, string Display)> SetCells(int sheet, int row, int col, IReadOnlyList<IReadOnlyList<string>> values)
    {
        RequireEditable();
        var s = _sheets[sheet];
        var touched = new List<(int, int)>();
        for (var i = 0; i < values.Count; i++)
            for (var j = 0; j < values[i].Count; j++)
            {
                int r = row + i, c = col + j;
                if (r >= MaxRows || c >= MaxCols) continue;
                if (_csv is not null) { if (SetCsv(r, c, values[i][j])) touched.Add((r, c)); }
                else if (GetInput(sheet, r, c) != values[i][j]) { ApplyInput(s, r, c, values[i][j]); touched.Add((r, c)); }
            }
        if (touched.Count == 0) return [];
        Dirty = true;
        EnsureTableSize(s, touched.Max(t => t.Item1) + 1, touched.Max(t => t.Item2) + 1);
        if (_csv is not null)
        {
            var list = touched.Select(t => (sheet, t.Item1, t.Item2, _csv[t.Item1][t.Item2])).ToList();
            foreach (var (_, r, c, v) in list) s.Table.Rows[r][c] = v;
            return list;
        }
        return Recalculate(sheet, touched);
    }

    private bool SetCsv(int row, int col, string input)
    {
        while (_csv!.Count <= row) _csv.Add([]);
        var line = _csv[row];
        while (line.Count <= col) line.Add("");
        if (line[col] == input) return false;
        line[col] = input;
        var t = _sheets[0].Table;
        if (row < t.Rows.Count && col < t.Columns.Count) t.Rows[row][col] = input;
        RefreshFormat(_sheets[0], row, col);
        return true;
    }

    private static void ApplyInput(Sheet s, int row, int col, string input)
    {
        var cell = s.Ws!.Cell(row + 1, col + 1);
        if (input.Length == 0) cell.Clear(XLClearOptions.Contents);
        else if (input.Length > 1 && input[0] == '=')
        {
            try { cell.FormulaA1 = input[1..]; }
            catch (Exception ex) { throw new DocException("That formula is not valid: " + ex.Message, ex); }
        }
        else if (input[0] == '\'' || IsText(cell)) cell.Value = input[0] == '\'' ? input[1..] : input;
        else if (double.TryParse(input, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var num)) cell.Value = num;
        else if (TryCurrency(input, out var money)) cell.Value = money;
        else if (input.EndsWith('%') && double.TryParse(input[..^1], NumberStyles.Float, CultureInfo.CurrentCulture, out var pct))
        {
            cell.Value = pct / 100;
            if (IsGeneral(cell)) cell.Style.NumberFormat.NumberFormatId = 9;
        }
        else if (input.Equals("TRUE", StringComparison.OrdinalIgnoreCase) || input.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
            cell.Value = input.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
        else if (input.Any(char.IsDigit) && input.IndexOfAny(['/', '-', ':', '.']) > 0
                 && DateTime.TryParse(input, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var date))
        {
            cell.Value = date;
            if (IsGeneral(cell)) cell.Style.NumberFormat.NumberFormatId = date.TimeOfDay == TimeSpan.Zero ? 14 : 22;
        }
        else cell.Value = input;
        if (cell.HasFormula) s.Formulas.Add((row, col)); else s.Formulas.Remove((row, col));
    }

    private static bool TryCurrency(string input, out double value)
    {
        var sym = CultureInfo.CurrentCulture.NumberFormat.CurrencySymbol;
        var t = input.Trim();
        if (t.StartsWith(sym, StringComparison.Ordinal) || t.StartsWith('$') || t.StartsWith('₹'))
            return double.TryParse(t.TrimStart('$', '₹').Replace(sym, ""), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out value);
        value = 0;
        return false;
    }

    private static bool IsText(IXLCell cell) => cell.Style.NumberFormat.NumberFormatId == 49 || cell.Style.NumberFormat.Format == "@";

    /// <summary>Recalculates formulas and returns the shown text of the edited cells and every formula whose result changed.</summary>
    private List<(int Sheet, int Row, int Col, string Display)> Recalculate(int sheet, IReadOnlyCollection<(int R, int C)> edited)
    {
        try { _wb!.RecalculateAllFormulas(); } catch { /* unsupported function: Excel recalculates on open */ }
        var changed = new List<(int, int, int, string)>();
        var editedSet = edited.ToHashSet();
        for (var i = 0; i < _sheets.Count; i++)
        {
            var sh = _sheets[i];
            IEnumerable<(int R, int C)> cells = i == sheet ? sh.Formulas.Concat(editedSet).Distinct() : sh.Formulas;
            foreach (var (r, c) in cells)
            {
                if (r >= sh.Table.Rows.Count || c >= sh.Table.Columns.Count) continue;
                var cell = sh.Ws!.Cell(r + 1, c + 1);
                var text = Display(cell, ColWidth(sh, c));
                var mine = i == sheet && editedSet.Contains((r, c));
                if (mine) RefreshFormat(sh, r, c, cell);
                if (!Equals(sh.Table.Rows[r][c] as string ?? "", text) || mine)
                {
                    changed.Add((i, r, c, text));
                    sh.Table.Rows[r][c] = text;
                }
            }
        }
        return changed;
    }

    private static bool IsGeneral(IXLCell cell) =>
        cell.Style.NumberFormat.NumberFormatId == 0 && string.IsNullOrEmpty(cell.Style.NumberFormat.Format);

    /// <summary>Grows a sheet's grid when edits land past its last row / column.</summary>
    private void EnsureTableSize(Sheet s, int rows, int cols)
    {
        var t = s.Table;
        rows = Math.Min(rows + 10, MaxRows);
        cols = Math.Min(cols + 2, MaxCols);
        if (rows <= t.Rows.Count && cols <= t.Columns.Count) return;
        var widths = s.ColumnWidths.ToList();
        while (t.Columns.Count < cols) { t.Columns.Add(ColumnName(t.Columns.Count), typeof(string)); widths.Add(s.Ws is { } ws ? Math.Round(ws.ColumnWidth * DigitPx + 5) : DefaultColumnWidth); }
        while (t.Rows.Count < rows) t.Rows.Add(t.NewRow());
        s.ColumnWidths = [.. widths];
        s.Version++;
    }

    /// <summary>Writes the workbook (or CSV) to <paramref name="path"/>; the source file is never modified.</summary>
    public void Save(string path)
    {
        RequireEditable();
        var tmp = path + ".part";
        try
        {
            if (_csv is not null) SaveCsv(tmp);
            else
            {
                _wb!.FullCalculationOnLoad = true; // Excel recomputes every formula when the copy is opened
                // The computed results are stored too, for viewers that do not calculate (phones, preview panes);
                // a function ClosedXML cannot evaluate leaves them out (Excel still recalculates).
                try { _wb.SaveAs(tmp, new SaveOptions { EvaluateFormulasBeforeSaving = true }); }
                catch (Exception ex) when (ex is not IOException and not UnauthorizedAccessException)
                {
                    _wb.SaveAs(tmp);
                }
            }
            File.Move(tmp, path, true);
            Dirty = false;
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    // ───────────────────────── CSV ─────────────────────────

    private void LoadCsv(string path)
    {
        _csvText = TextDoc.Load(path);
        var text = _csvText.Text;
        _delimiter = Path.GetExtension(path).Equals(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : GuessDelimiter(text);
        _csv = ParseCsv(text, _delimiter);
        while (_csv.Count > 0 && _csv[^1].All(string.IsNullOrEmpty)) _csv.RemoveAt(_csv.Count - 1);
        var cols = Math.Min(_csv.Count == 0 ? 0 : _csv.Max(r => r.Count), MaxCols);
        if (_csv.Count > MaxRows || cols >= MaxCols) ReadOnlyReason = "This file is too large to edit here; it is shown read-only.";
        var sheet = new Sheet { Name = Path.GetFileNameWithoutExtension(path) };
        LoadCsvSheet(sheet);
        _sheets.Add(sheet);
    }

    private void LoadCsvSheet(Sheet sheet)
    {
        var data = _csv!;
        var truncated = data.Count > MaxRows;
        var cols = Math.Min(data.Count == 0 ? 0 : data.Max(r => r.Count), MaxCols);
        var rows = Math.Min(data.Count, MaxRows);
        var table = NewTable(rows + (truncated ? 0 : ExtraRows), cols + ExtraCols);
        var widths = new double[table.Columns.Count];
        Array.Fill(widths, DefaultColumnWidth);
        table.BeginLoadData();
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < Math.Min(data[r].Count, cols); c++)
            {
                table.Rows[r][c] = data[r][c];
                if (r < 500) widths[c] = Math.Max(widths[c], Math.Min(320, data[r][c].Length * 7.2 + 12));
            }
        table.EndLoadData();
        table.AcceptChanges();
        sheet.Truncated = truncated;
        sheet.ColumnWidths = widths;
        sheet.Formats.Clear();
        for (var r = 0; r < Math.Min(rows, 5000); r++)
            for (var c = 0; c < Math.Min(data[r].Count, cols); c++)
                if (data[r][c].Length > 0 && double.TryParse(data[r][c], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out _))
                    sheet.Formats[(r, c)] = CellFormat.Default with { IsNumber = true };
        sheet.Table = table;
        sheet.Version++;
    }

    private static char GuessDelimiter(string text)
    {
        var line = text.Split('\n', 2)[0];
        int Count(char d) { var n = 0; var q = false; foreach (var ch in line) { if (ch == '"') q = !q; else if (ch == d && !q) n++; } return n; }
        return new[] { ',', ';', '\t', '|' }.OrderByDescending(Count).First() is var best && Count(best) > 0 ? best : ',';
    }

    internal static List<List<string>> ParseCsv(string text, char delimiter)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"' && field.Length == 0) quoted = true;
            else if (ch == delimiter) { row.Add(field.ToString()); field.Clear(); }
            else if (ch is '\r' or '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                rows.Add(row); row = [];
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
        return rows;
    }

    private void SaveCsv(string path)
    {
        var rows = _csv!.Select(r => r.ToList()).ToList();
        foreach (var r in rows) while (r.Count > 0 && r[^1].Length == 0) r.RemoveAt(r.Count - 1);
        while (rows.Count > 0 && rows[^1].Count == 0) rows.RemoveAt(rows.Count - 1);
        var width = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        var sb = new StringBuilder();
        foreach (var r in rows)
        {
            for (var c = 0; c < width; c++)
            {
                if (c > 0) sb.Append(_delimiter);
                var v = c < r.Count ? r[c] : "";
                if (v.IndexOfAny([_delimiter, '"', '\r', '\n']) >= 0 || v.StartsWith(' ') || v.EndsWith(' '))
                    sb.Append('"').Append(v.Replace("\"", "\"\"")).Append('"');
                else sb.Append(v);
            }
            sb.Append('\n');
        }
        _csvText!.Text = sb.ToString();
        _csvText.Save(path);
    }

    public void Dispose()
    {
        _wb?.Dispose();
        _source?.Dispose();
    }
}
