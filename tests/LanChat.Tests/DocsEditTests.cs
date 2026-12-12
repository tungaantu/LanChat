using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Xps.Packaging;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using LanChat.Docs;
using LanChat.Docs.Print;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LanChat.Tests;

/// <summary>The ribbon features of the built-in editors (formatting, structure, styles, page setup) and printing.</summary>
public sealed class DocsEditTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lanchat-docs2-" + Guid.NewGuid().ToString("N"));

    public DocsEditTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string P(string name) => Path.Combine(_dir, name);

    private static void Sta(Action action)
    {
        Exception? error = null;
        var t = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private static string N(double v) => v.ToString(CultureInfo.CurrentCulture);

    private void MakeBudget(string path)
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("Budget");
        ws.Cell("A1").Value = "Item"; ws.Cell("B1").Value = "Qty"; ws.Cell("C1").Value = "Price"; ws.Cell("D1").Value = "Total";
        ws.Range("A1:D1").Style.Font.Bold = true;
        string[] items = ["Pens", "Paper", "Ink", "Clips"];
        double[] qty = [10, 2, 5, 40];
        double[] price = [1.5, 4, 12.25, 0.1];
        for (var i = 0; i < items.Length; i++)
        {
            var r = i + 2;
            ws.Cell(r, 1).Value = items[i];
            ws.Cell(r, 2).Value = qty[i];
            ws.Cell(r, 3).Value = price[i];
            ws.Cell(r, 4).FormulaA1 = $"B{r}*C{r}";
        }
        ws.Cell("D6").FormulaA1 = "SUM(D2:D5)";
        ws.Cell("A2").Style.Fill.SetBackgroundColor(XLColor.FromHtml("#DDEBF7"));
        wb.AddWorksheet("Notes").Cell("A1").Value = "Budget total";
        wb.Worksheet("Notes").Cell("B1").FormulaA1 = "Budget!D6";
        wb.SaveAs(path);
    }

    private static List<ValidationErrorInfo> ValidateXlsx(string path)
    {
        using var doc = SpreadsheetDocument.Open(path, false);
        return new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc).ToList();
    }

    private static List<ValidationErrorInfo> ValidateDocx(string path)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        return new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc).ToList();
    }

    private static string Describe(IEnumerable<ValidationErrorInfo> errors) =>
        string.Join("\n", errors.Select(e => $"{e.Path?.XPath}: {e.Description}"));

    // ───────────────────────── Excel ─────────────────────────

    [Fact]
    public void Excel_formats_are_read_shown_and_saved()
    {
        var src = P("budget.xlsx");
        var dst = P("budget (edited).xlsx");
        MakeBudget(src);
        double digit = 7;
        using (var doc = SheetDoc.Load(src))
        {
            Assert.True(doc.GetFormat(0, 0, 0).Bold);
            Assert.Equal("DDEBF7", doc.GetFormat(0, 1, 0).Fill);
            Assert.True(doc.GetFormat(0, 1, 1).IsNumber);
            Assert.Equal(HAlign.Right, doc.GetFormat(0, 1, 1).EffectiveAlign);
            Assert.Equal(CellFormat.Default, doc.GetFormat(0, 30, 30));
            Assert.True(doc.Sheets[0].ColumnWidths.Length >= 4);

            var range = new CellRange(1, 1, 4, 2);
            doc.Format(0, range, new FormatChange { Bold = true, Italic = true, Color = "C00000", Fill = "FFFF00", HAlign = HAlign.Center, VAlign = VAlign.Center, Wrap = true, Border = BorderPreset.All, Font = "Arial", Size = 14 });
            var f = doc.GetFormat(0, 2, 2);
            Assert.True(f is { Bold: true, Italic: true, Color: "C00000", Fill: "FFFF00", HAlign: HAlign.Center, VAlign: VAlign.Center, Wrap: true, Font: "Arial", Size: 14 });
            Assert.Equal(Edges.All, f.Borders);
            Assert.True(doc.WrapsText(0, 2));
            Assert.True(doc.Sheets[0].Version > 0);

            var shown = doc.Format(0, new CellRange(1, 2, 4, 2), new FormatChange { Number = NumberKind.Currency });
            var price = shown.Single(c => c is { Row: 1, Col: 2 }).Display;
            Assert.True(price.Contains(CultureInfo.CurrentCulture.NumberFormat.CurrencySymbol) && price.Contains("1.50"), price + " / " + CultureInfo.CurrentCulture.Name);
            shown = doc.Format(0, new CellRange(1, 1, 1, 1), new FormatChange { Decimals = +1 });
            Assert.Equal(10.0.ToString("0.0", CultureInfo.CurrentCulture), shown.Single().Display);
            doc.Format(0, CellRange.Cell(6, 0), new FormatChange { Number = NumberKind.Percent });
            doc.SetCell(0, 6, 0, N(0.25));
            Assert.Contains("25", doc.Text(0, 6, 0));
            doc.Format(0, new CellRange(1, 3, 1, 3), new FormatChange { Underline = true, Strike = true, Border = BorderPreset.Thick });
            Assert.True(doc.GetFormat(0, 1, 3) is { Underline: true, Strike: true, ThickBorders: true });

            doc.Format(0, new CellRange(1, 0, 1, 0), new FormatChange { Fill = "" });
            Assert.Null(doc.GetFormat(0, 1, 0).Fill);

            // Merge & centre keeps the top-left value; again unmerges.
            doc.SetCell(0, 8, 0, "Title");
            doc.SetCell(0, 8, 1, "lost");
            var merged = doc.MergeOrUnmerge(0, new CellRange(8, 0, 8, 3));
            Assert.Contains(merged, c => c is { Row: 8, Col: 1, Display: "" });
            Assert.Equal(new CellRange(8, 0, 8, 3), doc.MergeAt(0, 8, 2));
            Assert.Equal(HAlign.Center, doc.GetFormat(0, 8, 0).HAlign);
            doc.MergeOrUnmerge(0, new CellRange(8, 0, 8, 0));
            Assert.Null(doc.MergeAt(0, 8, 2));
            doc.MergeOrUnmerge(0, new CellRange(8, 0, 8, 3));

            doc.SetColumnWidth(0, 0, 160);
            digit = doc.DigitPx;
            Assert.InRange(digit, 6.5, 8); // Calibri 11's digit, as measured from the font
            doc.Clear(0, CellRange.Cell(1, 3), ClearKind.Formats);
            Assert.False(doc.GetFormat(0, 1, 3).Underline);
            doc.Save(dst);
        }

        Assert.Empty(ValidateXlsx(dst));
        using var re = new XLWorkbook(dst);
        var s = re.Worksheet("Budget");
        Assert.True(s.Cell("C3").Style.Font.Bold);
        Assert.Equal("Arial", s.Cell("C3").Style.Font.FontName);
        Assert.Equal(14, s.Cell("C3").Style.Font.FontSize);
        Assert.Equal(XLAlignmentHorizontalValues.Center, s.Cell("C3").Style.Alignment.Horizontal);
        Assert.True(s.Cell("C3").Style.Alignment.WrapText);
        Assert.Equal(XLBorderStyleValues.Thin, s.Cell("C3").Style.Border.LeftBorder);
        Assert.Equal(XLFillPatternValues.None, s.Cell("A2").Style.Fill.PatternType);
        Assert.Contains(CultureInfo.CurrentCulture.NumberFormat.CurrencySymbol, s.Cell("C2").Style.NumberFormat.Format);
        Assert.Equal("0.0", s.Cell("B2").Style.NumberFormat.Format);
        Assert.Single(s.MergedRanges);
        Assert.Equal("A9:D9", s.MergedRanges.First().RangeAddress.ToString());
        Assert.Equal("Title", s.Cell("A9").GetString());
        Assert.Equal((160 - 5) / digit, s.Column(1).Width, 1);
        Assert.False(s.Cell("D2").Style.Font.Underline != XLFontUnderlineValues.None);
    }

    [Fact]
    public void Excel_rows_grow_to_fit_a_big_font_unless_their_height_is_set()
    {
        var src = P("title.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("S");
            ws.Cell("A1").Value = "Quarterly sales";
            ws.Cell("A1").Style.Font.FontSize = 16;
            ws.Cell("A3").Value = "Fixed";
            ws.Cell("A3").Style.Font.FontSize = 16;
            ws.Row(3).Height = 12;
            ws.Cell("A5").Value = "normal";
            wb.SaveAs(src);
        }
        using var doc = SheetDoc.Load(src);
        Assert.True(doc.RowHeight(0, 0) >= 16 * 96 / 72.0 * 1.3, doc.RowHeight(0, 0).ToString());
        Assert.Equal(16, doc.RowHeight(0, 2), 0);
        Assert.Equal(SheetDoc.DefaultRowHeight, doc.RowHeight(0, 4));
    }

    [Fact]
    public void Excel_rows_columns_sort_find_replace_paste_and_sheets()
    {
        var src = P("budget.xlsx");
        var dst = P("budget (edited).xlsx");
        MakeBudget(src);
        using (var doc = SheetDoc.Load(src))
        {
            var before = doc.Sheets[0].Table;
            doc.InsertRows(0, 1, 2);                         // two rows above "Pens"
            Assert.NotSame(before, doc.Sheets[0].Table);
            Assert.Equal("Pens", doc.Text(0, 3, 0));
            Assert.Equal("=SUM(D4:D7)", doc.GetInput(0, 7, 3));  // formula moved down and its range grew
            Assert.Equal("=Budget!D8", doc.GetInput(1, 0, 1));    // other sheet follows
            doc.DeleteRows(0, 1, 2);
            Assert.Equal("Pens", doc.Text(0, 1, 0));
            doc.InsertColumns(0, 1);                         // empty column B
            Assert.Equal("Qty", doc.Text(0, 0, 2));
            Assert.Equal("=C2*D2", doc.GetInput(0, 1, 4));
            doc.DeleteColumns(0, 1);
            Assert.Equal("Qty", doc.Text(0, 0, 1));

            // Sort by price, descending; the bold header row stays on top and the total row (separated by nothing) is part of the block.
            var sorted = doc.Sort(0, CellRange.Cell(2, 2), 2, descending: true);
            Assert.Equal(1, sorted.Row1);
            Assert.Equal("Price", doc.Text(0, 0, 2));
            Assert.Equal("Ink", doc.Text(0, 1, 0));
            Assert.Equal("=B2*C2", doc.GetInput(0, 1, 3));   // formulas follow their rows

            // Find / replace.
            Assert.Equal((3, 0), doc.Find(0, "pens", 0, 0));
            Assert.Null(doc.Find(0, "pens", 0, 0, matchCase: true));
            var (count, _) = doc.ReplaceAll(0, "Pen", "Marker");
            Assert.Equal(1, count);
            Assert.NotNull(doc.Find(0, "Markers", 0, 0, wholeCell: true));
            Assert.Empty(doc.Replace(0, 1, 3, "B", "X"));     // formulas are not touched

            // Paste a block (tab-separated, as Excel copies it) and compute one AutoSum.
            var block = SheetDoc.ParseClipboard($"Staples\t{N(3)}\t{N(2)}\r\nTape\t{N(1)}\t{N(5)}\r\n");
            Assert.Equal(2, block.Count);
            doc.SetCells(0, 6, 0, block);
            Assert.Equal("Tape", doc.Text(0, 7, 0));
            var (row, col, formula) = doc.SuggestFunction(0, CellRange.Cell(8, 1), "SUM");
            Assert.Equal((8, 1, "=SUM(B7:B8)"), (row, col, formula));
            doc.SetCell(0, row, col, formula);
            Assert.Equal(4, double.Parse(doc.Text(0, 8, 1), CultureInfo.CurrentCulture));
            Assert.Equal((5, 2, "=AVERAGE(C2:C5)"), doc.SuggestFunction(0, new CellRange(1, 2, 4, 2), "AVERAGE"));
            Assert.Equal("Item\tQty\r\n", doc.CopyText(0, new CellRange(0, 0, 0, 1)));

            // Sheets.
            var added = doc.AddSheet(0, "Summary");
            Assert.Equal(1, added);
            Assert.Equal("Summary", doc.Sheets[1].Name);
            Assert.Throws<DocException>(() => doc.RenameSheet(1, "Notes"));
            doc.RenameSheet(1, "Totals");
            doc.SetCell(1, 0, 0, "=SUM(Budget!D2:D5)");
            doc.DeleteSheet(2);                               // "Notes"
            Assert.Equal(["Budget", "Totals"], doc.Sheets.Select(x => x.Name));
            doc.Clear(0, new CellRange(7, 0, 7, 2));
            Assert.Equal("", doc.Text(0, 7, 0));
            doc.Save(dst);
        }

        Assert.Empty(ValidateXlsx(dst));
        using var re = new XLWorkbook(dst);
        Assert.Equal(["Budget", "Totals"], re.Worksheets.Select(w => w.Name));
        var s = re.Worksheet("Budget");
        Assert.Equal("Ink", s.Cell("A2").GetString());
        Assert.Equal("Markers", s.Column(1).CellsUsed().Select(c => c.GetString()).First(v => v.StartsWith("Mark")));
        Assert.Equal("SUM(B7:B8)", s.Cell("B9").FormulaA1);
        Assert.Equal("SUM(Budget!D2:D5)", re.Worksheet("Totals").Cell("A1").FormulaA1);
    }

    [Fact]
    public void Csv_keeps_values_only_but_supports_rows_and_sorting()
    {
        var src = P("people.csv");
        var dst = P("people (edited).csv");
        File.WriteAllText(src, "Name,Age\r\nZoe,31\r\nAmy,7\r\nBob,45\r\n");
        using (var doc = SheetDoc.Load(src))
        {
            Assert.Throws<DocException>(() => doc.Format(0, CellRange.Cell(0, 0), new FormatChange { Bold = true }));
            Assert.Throws<DocException>(() => doc.AddSheet(0));
            Assert.False(doc.CanManageSheets);
            doc.Sort(0, CellRange.Cell(1, 1), 1, descending: false);   // numbers sort as numbers, header stays
            Assert.Equal(["Name", "Amy", "Zoe", "Bob"], Enumerable.Range(0, 4).Select(r => doc.Text(0, r, 0)));
            doc.InsertRows(0, 1);
            doc.SetCell(0, 1, 0, "New");
            doc.InsertColumns(0, 1);
            doc.DeleteColumns(0, 1);
            Assert.Equal(1, doc.ReplaceAll(0, "Bob", "Rob").Count);
            doc.Save(dst);
        }
        Assert.Equal("Name,Age\r\nNew,\r\nAmy,7\r\nZoe,31\r\nRob,45\r\n", File.ReadAllText(dst));
    }

    [Theory]
    [InlineData("0", 1, "0.0")]
    [InlineData("0.00", 1, "0.000")]
    [InlineData("0.00", -1, "0.0")]
    [InlineData("0.0", -1, "0")]
    [InlineData("#,##0", 1, "#,##0.0")]
    [InlineData("\"$\"#,##0.00;-\"$\"#,##0.00", -1, "\"$\"#,##0.0;-\"$\"#,##0.0")]
    [InlineData("0%", 1, "0.0%")]
    [InlineData("General", 1, "0.0")]
    public void Decimal_places_are_added_and_removed(string code, int delta, string expected) =>
        Assert.Equal(expected, SheetDoc.AdjustDecimals(code, delta));

    [Fact]
    public void Copying_within_a_workbook_pastes_formulas_and_formats_and_fills_the_selection()
    {
        var src = P("budget.xlsx");
        var dst = P("budget (pasted).xlsx");
        MakeBudget(src);
        using (var doc = SheetDoc.Load(src))
        {
            // One formula into a column of cells: each copy's references move with it (Excel's fill).
            doc.SetCell(0, 1, 4, "=D2*2");
            using (var clip = doc.CopyClip(0, CellRange.Cell(1, 4))!)
            {
                var (_, filled) = doc.PasteClip(0, new CellRange(2, 4, 4, 4), clip);
                Assert.Equal(new CellRange(2, 4, 4, 4), filled);
            }
            Assert.Equal("=D3*2", doc.GetInput(0, 2, 4));
            Assert.Equal("=D5*2", doc.GetInput(0, 4, 4));
            Assert.Equal(N(8), doc.Text(0, 4, 4));

            // A block keeps its formats; absolute references stay; a selection two blocks wide gets two copies.
            doc.SetCell(0, 1, 5, "=$B$2+C2");
            using (var clip = doc.CopyClip(0, new CellRange(0, 0, 1, 5))!)
            {
                Assert.Equal(doc.CopyText(0, new CellRange(0, 0, 1, 5)), clip.Text);
                var (_, filled) = doc.PasteClip(0, new CellRange(9, 0, 10, 11), clip);
                Assert.Equal(new CellRange(9, 0, 10, 11), filled);
            }
            Assert.True(doc.GetFormat(0, 9, 0).Bold);
            Assert.True(doc.GetFormat(0, 9, 6).Bold);
            Assert.Equal("DDEBF7", doc.GetFormat(0, 10, 0).Fill);
            Assert.Equal("=$B$2+C11", doc.GetInput(0, 10, 5));
            Assert.Equal("=$B$2+I11", doc.GetInput(0, 10, 11));
            Assert.Equal("Pens", doc.Text(0, 10, 6));

            // Cut and paste moves: the formula keeps pointing where it did, even though the source was cleared.
            var cut = doc.CopyClip(0, CellRange.Cell(5, 3), cut: true)!;
            doc.Clear(0, CellRange.Cell(5, 3));
            doc.PasteClip(0, new CellRange(14, 3, 16, 3), cut);
            cut.Dispose();
            Assert.Equal("", doc.GetInput(0, 5, 3));
            Assert.Equal("=SUM(D2:D5)", doc.GetInput(0, 14, 3));
            Assert.Equal("", doc.GetInput(0, 15, 3)); // a cut block is pasted once
            doc.Save(dst);
        }
        Assert.Empty(ValidateXlsx(dst));
        using var wb = new XLWorkbook(dst);
        Assert.Equal("$B$2+I11", wb.Worksheet(1).Cell("L11").FormulaA1);
        Assert.Equal(8, wb.Worksheet(1).Cell("E5").CachedValue.GetNumber(), 6); // results are stored for non-calculating viewers
    }

    [Theory]
    [InlineData(6746.24333333333, 8, "6746.243")]
    [InlineData(6746.24333333333, 11, "6746.243333")]
    [InlineData(0.30000000000000004, 11, "0.3")]
    [InlineData(1234567890123, 11, "1.23457E+12")]
    [InlineData(0.0000012345, 11, "1.2345E-06")]
    [InlineData(100000, 11, "100000")]
    [InlineData(123456789, 8, "1.23E+08")]
    [InlineData(-0.25, 8, "-0.25")]
    [InlineData(99999, 4, "####")]
    public void General_numbers_are_rounded_to_fit_their_column_like_Excel(double value, int chars, string shown)
    {
        var expected = shown.Replace(".", CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator);
        Assert.Equal(expected, SheetDoc.GeneralNumber(value, chars));
    }

    [Fact]
    public void Numbers_too_wide_for_their_column_show_hashes_until_it_is_widened()
    {
        var src = P("wide.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("S");
            ws.Cell("A1").Value = 1234567.891;
            ws.Cell("A1").Style.NumberFormat.Format = "#,##0.00";
            ws.Cell("B1").Value = 2.0 / 3;
            ws.Column(1).Width = 6;
            wb.SaveAs(src);
        }
        using var doc = SheetDoc.Load(src);
        Assert.Matches("^#+$", doc.Text(0, 0, 0));
        Assert.Equal(SheetDoc.GeneralNumber(2.0 / 3, 8), doc.Text(0, 0, 1)); // a default column holds 8 digits
        doc.SetColumnWidth(0, 0, 200);
        Assert.DoesNotContain("#", doc.Text(0, 0, 0));
        Assert.EndsWith("567" + CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator + "89", doc.Text(0, 0, 0));
    }

    // ───────────────────────── Word ─────────────────────────

    private static TextRange FindText(FlowDocument d, string s)
    {
        for (var p = d.ContentStart; p is not null; p = p.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (p.GetPointerContext(LogicalDirection.Forward) != TextPointerContext.Text) continue;
            var i = p.GetTextInRun(LogicalDirection.Forward).IndexOf(s, StringComparison.Ordinal);
            if (i < 0) continue;
            var start = p.GetPositionAtOffset(i)!;
            return new TextRange(start, start.GetPositionAtOffset(s.Length)!);
        }
        throw new Xunit.Sdk.XunitException("not found: " + s);
    }

    private static byte[] Png(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (var i = 0; i < px.Length; i += 4) { px[i] = 30; px[i + 1] = 160; px[i + 2] = 60; px[i + 3] = 255; }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    [Fact]
    public void Word_styles_spacing_highlight_pictures_breaks_links_tables_and_page_setup_are_saved()
    {
        var src = P("report.docx");
        var dst = P("report (edited).docx");
        DocsTests.MakeDocx(src);
        var picture = P("logo.png");
        File.WriteAllBytes(picture, Png(120, 60));
        Sta(() =>
        {
            var doc = WordDoc.Load(src);
            var paras = doc.Paragraphs().ToList();
            var sales = paras.First(p => new TextRange(p.ContentStart, p.ContentEnd).Text.StartsWith("Sales", StringComparison.Ordinal));
            Assert.Equal("Normal", doc.StyleNameOf(sales));
            Assert.Equal("Heading 1", doc.StyleNameOf(paras[0]));

            doc.ApplyStyle(sales, "Heading 2");              // not in the file: the definition is added
            Assert.Equal("Heading 2", doc.StyleNameOf(sales));
            FindText(doc.Document, "12%").ApplyPropertyValue(TextElement.BackgroundProperty, new SolidColorBrush(Colors.Yellow));
            FindText(doc.Document, "First").ApplyPropertyValue(TextElement.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0xFF, 0xCC, 0x99)));
            FindText(doc.Document, "point").ApplyPropertyValue(Inline.BaselineAlignmentProperty, BaselineAlignment.Superscript);
            var second = paras.First(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Contains("Second point", StringComparison.Ordinal));
            WordDoc.SetLineSpacing(second, 1.5);
            Assert.Equal(1.5, WordDoc.LineSpacingOf(second), 2);
            paras[0].Margin = new Thickness(48, paras[0].Margin.Top, 0, paras[0].Margin.Bottom);   // "increase indent"

            var see = FindText(doc.Document, "See ");
            WordDoc.CreatePicture(picture, 300, see.Start);
            WordDoc.CreatePageBreak(see.End);
            var quarter = FindText(doc.Document, "quarter");
            WordDoc.LinkRange(quarter.Start, quarter.End, new Uri("https://example.org/q3"));
            WordDoc.CreateLink("help", new Uri("mailto:help@example.com"), FindText(doc.Document, "Sales").Start);
            var table = doc.CreateTable(2, 3);
            doc.Document.Blocks.Add(table);
            ((Paragraph)table.RowGroups[0].Rows[1].Cells[2].Blocks.FirstBlock).Inlines.Add(new Run("cell text"));
            var clear = FindText(doc.Document, "Quarterly");
            doc.ClearFormatting(clear);

            doc.SetPage(doc.Page with { Width = doc.Page.Height, Height = doc.Page.Width, Margin = new Thickness(48) });
            Assert.True(doc.Page.Landscape);
            doc.Save(src, dst);
        });

        var errors = ValidateDocx(dst);
        Assert.True(errors.Count == 0, Describe(errors));

        using (var w = WordprocessingDocument.Open(dst, false))
        {
            var main = w.MainDocumentPart!;
            var body = main.Document!.Body!;
            var styles = main.StyleDefinitionsPart!.Styles!;
            Assert.Contains(styles.Elements<W.Style>(), s => s.StyleId == "Heading2" && s.StyleName?.Val == "heading 2");
            var sales = body.Descendants<W.Paragraph>().First(p => p.InnerText.Contains("Sales grew"));
            Assert.Equal("Heading2", sales.ParagraphProperties?.ParagraphStyleId?.Val?.Value);
            Assert.Contains(body.Descendants<W.Highlight>(), h => h.Val?.InnerText == "yellow");
            Assert.Contains(body.Descendants<W.Shading>(), s => s.Fill?.Value == "FFCC99");
            Assert.Contains(body.Descendants<W.VerticalTextAlignment>(), v => v.Val?.InnerText == "superscript");
            var second = body.Descendants<W.Paragraph>().First(p => p.InnerText.StartsWith("Second"));
            Assert.Equal("360", second.ParagraphProperties?.SpacingBetweenLines?.Line?.Value);
            Assert.Equal("720", body.Elements<W.Paragraph>().First().ParagraphProperties?.Indentation?.Left?.Value);
            Assert.Equal(2, main.ImageParts.Count());
            Assert.Equal(2, body.Descendants<W.Drawing>().Count());
            Assert.Single(body.Descendants<DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties>(), d => d.Id!.Value > 1);
            Assert.Contains(body.Descendants<W.Break>(), b => b.Type?.InnerText == "page");
            Assert.Contains(main.HyperlinkRelationships, r => r.Uri.ToString() == "https://example.org/q3");
            Assert.Contains(main.HyperlinkRelationships, r => r.Uri.ToString() == "mailto:help@example.com");
            Assert.Equal(2, body.Elements<W.Table>().Count());
            Assert.Contains("cell text", body.Elements<W.Table>().Last().InnerText);
            var sect = body.Elements<W.SectionProperties>().Single();
            var size = sect.GetFirstChild<W.PageSize>()!;
            Assert.Equal(15840U, size.Width!.Value);
            Assert.Equal(12240U, size.Height!.Value);
            Assert.Equal("landscape", size.Orient!.InnerText);
            var margin = sect.GetFirstChild<W.PageMargin>()!;
            Assert.Equal(720U, margin.Left!.Value);
            Assert.Equal(720, margin.Top!.Value);
            Assert.Equal(720U, margin.Header!.Value);
            // "Clear formatting" on the heading removes its direct bold (it now matches the style) — nothing is left behind.
            var heading = body.Elements<W.Paragraph>().First();
            Assert.Null(heading.Descendants<W.RunProperties>().FirstOrDefault()?.Bold);
        }

        // Re-opened in the app, the edits show again.
        Sta(() =>
        {
            var again = WordDoc.Load(dst);
            Assert.True(again.Page.Landscape);
            Assert.Equal(48, again.Page.Margin.Left, 0);
            var sales = again.Paragraphs().First(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Contains("Sales grew"));
            Assert.Equal("Heading 2", again.StyleNameOf(sales));
        });
    }

    [Fact]
    public void A_chosen_style_survives_paragraphs_being_recreated_by_undo_or_split()
    {
        var src = P("report.docx");
        var dst = P("report (styled).docx");
        DocsTests.MakeDocx(src);
        Sta(() =>
        {
            var doc = WordDoc.Load(src);
            var rtb = new System.Windows.Controls.RichTextBox(doc.Document);
            var last = doc.Paragraphs().Last(p => new TextRange(p.ContentStart, p.ContentEnd).Text.Length > 0 && p.Parent is FlowDocument);
            doc.ApplyStyle(last, "Heading 2");
            // Enter at the end of the paragraph, then undo: WPF re-creates paragraphs from their local values.
            rtb.CaretPosition = last.ContentEnd;
            rtb.CaretPosition.InsertParagraphBreak();
            rtb.Undo();
            var again = doc.Paragraphs().First(p => new TextRange(p.ContentStart, p.ContentEnd).Text == new TextRange(last.ContentStart, last.ContentEnd).Text || p == last);
            Assert.Equal("Heading 2", doc.StyleNameOf(again));
            // A copy made the way the undo engine makes one (new object, same local values) keeps the style too.
            var copy = new Paragraph();
            var e = last.GetLocalValueEnumerator();
            while (e.MoveNext()) if (!e.Current.Property.ReadOnly) copy.SetValue(e.Current.Property, e.Current.Value);
            Assert.Equal("Heading 2", doc.StyleNameOf(copy));
            doc.Save(src, dst);
        });
        Assert.Empty(ValidateDocx(dst));
        using var w = WordprocessingDocument.Open(dst, false);
        Assert.Contains(w.MainDocumentPart!.Document!.Body!.Descendants<W.Paragraph>(), p => p.ParagraphProperties?.ParagraphStyleId?.Val?.Value == "Heading2");
    }

    // ───────────────────────── printing ─────────────────────────

    private static void WriteXps(DocumentPaginator paginator, string path)
    {
        using var xps = new XpsDocument(path, FileAccess.ReadWrite);
        XpsDocument.CreateXpsDocumentWriter(xps).Write(paginator);
    }

    private static int Dark(DocumentPage page)
    {
        var size = page.Size;
        var bmp = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(page.Visual);
        var px = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
        bmp.CopyPixels(px, bmp.PixelWidth * 4, 0);
        var n = 0;
        for (var i = 0; i < px.Length; i += 4) if (px[i + 3] > 0 && px[i] < 128 && px[i + 1] < 128 && px[i + 2] < 128) n++;
        return n;
    }

    [Fact]
    public void Paginators_lay_out_word_excel_text_pictures_and_pdf()
    {
        var docx = P("report.docx");
        DocsTests.MakeDocx(docx);
        var xlsx = P("big.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("Data");
            for (var r = 1; r <= 160; r++)
                for (var c = 1; c <= 14; c++) ws.Cell(r, c).Value = r == 1 ? $"Column {c}" : r * c;
            ws.Range("A1:N1").Style.Font.Bold = true;
            ws.Range("A1:N1").Style.Fill.SetBackgroundColor(XLColor.LightBlue);
            ws.Range("B3:D5").Merge();
            ws.Column(1).Width = 30;
            wb.AddWorksheet("Small").Cell("A1").Value = "hello";
            wb.SaveAs(xlsx);
        }
        var pdfPath = P("letter.pdf");
        DocsTests.MakePdf(pdfPath);

        Sta(() =>
        {
            var letter = new PrintSettings();
            // Word: one-page report, laid out on Letter with 1" margins.
            var word = PrintJob.ForWord(WordDoc.Load(docx), "report.docx");
            Assert.False(word.Defaults.Landscape);
            var wp = word.CreatePaginator(word.Defaults);
            wp.ComputePageCount();
            Assert.True(wp.PageCount >= 1);
            Assert.True(Dark(wp.GetPage(0)) > 300, "Word page is blank");
            WriteXps(word.CreatePaginator(word.Defaults), P("word.xps"));

            // Excel: down then over; fit-to-width makes one column band; all sheets adds pages.
            using var sheet = SheetDoc.Load(xlsx);
            var job = PrintJob.ForSheet(sheet, 0, "big.xlsx");
            Assert.True(job.IsSheet && job.HasManySheets);
            var normal = job.CreatePaginator(letter with { Gridlines = true });
            Assert.True(normal.PageCount >= 4, normal.PageCount.ToString());
            var fit = job.CreatePaginator(letter with { FitWidth = true });
            Assert.True(fit.PageCount < normal.PageCount);
            var all = job.CreatePaginator(letter with { FitWidth = true, AllSheets = true });
            Assert.Equal(fit.PageCount + 1, all.PageCount);
            Assert.True(Dark(normal.GetPage(0)) > 500, "sheet page is blank");
            var landscape = job.CreatePaginator(letter with { Landscape = true });
            Assert.True(landscape.PageSize.Width > landscape.PageSize.Height);
            WriteXps(fit, P("sheet.xps"));

            // Text: long files flow over several pages.
            var text = PrintJob.ForText(string.Join("\n", Enumerable.Range(1, 400).Select(i => $"Line {i}: the quick brown fox")), "notes.txt");
            var tp = text.CreatePaginator(text.Defaults);
            tp.ComputePageCount();
            Assert.True(tp.PageCount >= 5, tp.PageCount.ToString());

            // Picture: one page, fitted.
            var bmp = BitmapSource.Create(200, 100, 96, 96, PixelFormats.Gray8, null, new byte[200 * 100], 200);
            var image = PrintJob.ForImage(bmp, "photo.png", 90);
            Assert.False(image.Defaults.Landscape);   // turned 90°: taller than wide
            var ip = image.CreatePaginator(image.Defaults);
            Assert.Equal(1, ip.PageCount);
            Assert.True(Dark(ip.GetPage(0)) > 1000);

            // PDF pages through the Windows engine, then a page range.
            using var pdf = PdfDoc.LoadAsync(pdfPath).GetAwaiter().GetResult();
            var pp = PrintJob.ForPdf(pdf, "letter.pdf").CreatePaginator(new PrintSettings { Margin = new Thickness(24) });
            Assert.Equal(2, pp.PageCount);
            Assert.True(Dark(pp.GetPage(0)) > 100, "PDF page is blank");
            var range = new PageRangePaginator(pp, PrintJob.ParseRange("2", 2)!);
            Assert.Equal(1, range.PageCount);
            WriteXps(range, P("pdf.xps"));
        });
        foreach (var f in new[] { "word.xps", "sheet.xps", "pdf.xps" }) Assert.True(new FileInfo(P(f)).Length > 1000, f);
    }

    [Fact]
    public void Page_ranges_are_parsed()
    {
        Assert.Equal([0, 1, 2], PrintJob.ParseRange("", 3));
        Assert.Equal([0, 1, 2, 4], PrintJob.ParseRange("1-3, 5", 6));
        Assert.Equal([3, 4, 5], PrintJob.ParseRange("4-", 6));
        Assert.Null(PrintJob.ParseRange("0", 6));
        Assert.Null(PrintJob.ParseRange("7", 6));
        Assert.Null(PrintJob.ParseRange("3-1", 6));
        Assert.Null(PrintJob.ParseRange("a", 6));
    }
}
