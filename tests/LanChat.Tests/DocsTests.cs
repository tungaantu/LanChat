using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using LanChat.Docs;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LanChat.Tests;

/// <summary>The built-in viewers/editors: files are edited the way the toolbar does it, saved, validated and re-read.</summary>
public sealed class DocsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lanchat-docs-" + Guid.NewGuid().ToString("N"));

    public DocsTests() => Directory.CreateDirectory(_dir);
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

    // ───────────────────────── Word ─────────────────────────

    private static byte[] Png(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (var i = 0; i < px.Length; i += 4) { px[i] = 200; px[i + 1] = 80; px[i + 2] = 30; px[i + 3] = 255; }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, w * 4);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    private static W.Run ImageRun(string relId, long cx, long cy) => new(new W.Drawing(new DW.Inline(
        new DW.Extent { Cx = cx, Cy = cy },
        new DW.EffectExtent { LeftEdge = 0, TopEdge = 0, RightEdge = 0, BottomEdge = 0 },
        new DW.DocProperties { Id = 1U, Name = "Picture 1" },
        new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
        new A.Graphic(new A.GraphicData(new PIC.Picture(
                new PIC.NonVisualPictureProperties(new PIC.NonVisualDrawingProperties { Id = 0U, Name = "chart.png" }, new PIC.NonVisualPictureDrawingProperties()),
                new PIC.BlipFill(new A.Blip { Embed = relId }, new A.Stretch(new A.FillRectangle())),
                new PIC.ShapeProperties(new A.Transform2D(new A.Offset { X = 0, Y = 0 }, new A.Extents { Cx = cx, Cy = cy }),
                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
            { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
    { DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U }));

    private static W.Paragraph Para(string? style, params OpenXmlElement[] content)
    {
        var p = new W.Paragraph();
        if (style is not null) p.Append(new W.ParagraphProperties(new W.ParagraphStyleId { Val = style }));
        p.Append(content);
        return p;
    }

    private static W.Run T(string text, W.RunProperties? rPr = null)
    {
        var r = new W.Run();
        if (rPr is not null) r.Append(rPr);
        r.Append(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve });
        return r;
    }

    private static W.Paragraph Bullet(string text) => new(
        new W.ParagraphProperties(new W.NumberingProperties(new W.NumberingLevelReference { Val = 0 }, new W.NumberingId { Val = 1 })), T(text));

    private static W.TableCell Cell(string text) => new(new W.TableCellProperties(new W.TableCellWidth { Width = "2400", Type = W.TableWidthUnitValues.Dxa }), new W.Paragraph(T(text)));

    internal static void MakeDocx(string path)
    {
        using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
        var main = doc.AddMainDocumentPart();
        main.AddNewPart<StyleDefinitionsPart>().Styles = new W.Styles(
            new W.DocDefaults(
                new W.RunPropertiesDefault(new W.RunPropertiesBaseStyle(new W.RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" }, new W.FontSize { Val = "22" })),
                new W.ParagraphPropertiesDefault(new W.ParagraphPropertiesBaseStyle(new W.SpacingBetweenLines { After = "160" }))),
            new W.Style(new W.StyleName { Val = "Normal" }, new W.PrimaryStyle()) { Type = W.StyleValues.Paragraph, StyleId = "Normal", Default = true },
            new W.Style(new W.StyleName { Val = "heading 1" }, new W.BasedOn { Val = "Normal" },
                new W.StyleParagraphProperties(new W.Justification { Val = W.JustificationValues.Center }),
                new W.StyleRunProperties(new W.Bold(), new W.Color { Val = "2F5496" }, new W.FontSize { Val = "32" }))
            { Type = W.StyleValues.Paragraph, StyleId = "Heading1" });
        main.AddNewPart<NumberingDefinitionsPart>().Numbering = new W.Numbering(
            new W.AbstractNum(new W.Level(new W.StartNumberingValue { Val = 1 }, new W.NumberingFormat { Val = W.NumberFormatValues.Bullet },
                new W.LevelText { Val = "•" }, new W.LevelJustification { Val = W.LevelJustificationValues.Left },
                new W.PreviousParagraphProperties(new W.Indentation { Left = "720", Hanging = "360" })) { LevelIndex = 0 }) { AbstractNumberId = 0 },
            new W.NumberingInstance(new W.AbstractNumId { Val = 0 }) { NumberID = 1 });
        var img = main.AddImagePart(ImagePartType.Png);
        using (var ms = new MemoryStream(Png(40, 20))) img.FeedData(ms);
        var link = main.AddHyperlinkRelationship(new Uri("https://example.com/"), true);

        var body = new W.Body(
            Para("Heading1", T("Quarterly report")),
            Para(null, new W.BookmarkStart { Id = "0", Name = "growth" }, T("Sales grew "), T("12%", new W.RunProperties(new W.Bold())),
                T(" this quarter."), new W.BookmarkEnd { Id = "0" }),
            Bullet("First point"),
            Bullet("Second point"),
            Para(null, T("Page "), new W.Run(new W.FieldChar { FieldCharType = W.FieldCharValues.Begin }),
                new W.Run(new W.FieldCode(" PAGE ") { Space = SpaceProcessingModeValues.Preserve }),
                new W.Run(new W.FieldChar { FieldCharType = W.FieldCharValues.Separate }), T("1"),
                new W.Run(new W.FieldChar { FieldCharType = W.FieldCharValues.End })),
            Para(null, T("See "), new W.Hyperlink(T("our site", new W.RunProperties(new W.Underline { Val = W.UnderlineValues.Single }))) { Id = link.Id }),
            new W.Table(
                new W.TableProperties(new W.TableWidth { Width = "0", Type = W.TableWidthUnitValues.Auto },
                    new W.TableBorders(new W.TopBorder { Val = W.BorderValues.Single, Size = 4 }, new W.BottomBorder { Val = W.BorderValues.Single, Size = 4 })),
                new W.TableGrid(new W.GridColumn { Width = "2400" }, new W.GridColumn { Width = "2400" }),
                new W.TableRow(Cell("Item"), Cell("Qty")),
                new W.TableRow(Cell("Pens"), Cell("10"))),
            Para(null, T("Chart: "), ImageRun(main.GetIdOfPart(img), 40 * 9525, 20 * 9525)),
            new W.SectionProperties(new W.PageSize { Width = 12240, Height = 15840 },
                new W.PageMargin { Top = 1440, Right = 1440, Bottom = 1440, Left = 1440, Header = 720, Footer = 720, Gutter = 0 }));
        main.Document = new W.Document(body);
        main.Document.Save();
    }

    private static TextRange Find(FlowDocument d, string s)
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

    private static List<ValidationErrorInfo> Validate(string path)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        return new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc).ToList();
    }

    private static string Describe(IEnumerable<ValidationErrorInfo> errors) =>
        string.Join("\n", errors.Select(e => $"{e.Path?.XPath}: {e.Description}"));

    [Fact]
    public void Word_round_trip_without_edits_keeps_everything()
    {
        var src = P("report.docx");
        var dst = P("report (copy).docx");
        MakeDocx(src);
        Assert.Empty(Validate(src));

        Sta(() =>
        {
            var doc = WordDoc.Load(src);
            Assert.Contains(doc.ReadOnlyParts, x => x.Contains("fields"));
            Assert.Equal(816, doc.PageWidth, 0);
            doc.Save(src, dst);
        });

        var errors = Validate(dst);
        Assert.True(errors.Count == 0, Describe(errors));
        using var a = WordprocessingDocument.Open(src, false);
        using var b = WordprocessingDocument.Open(dst, false);
        var pa = a.MainDocumentPart!.Document!.Body!.ChildElements.ToList();
        var pb = b.MainDocumentPart!.Document!.Body!.ChildElements.ToList();
        Assert.Equal(pa.Count, pb.Count);
        for (var i = 0; i < pa.Count; i++)
        {
            Assert.Equal(pa[i].GetType(), pb[i].GetType());
            Assert.Equal(pa[i].InnerText, pb[i].InnerText);
        }
        // Read-only (field) paragraph, picture, table properties and section are kept byte for byte.
        Assert.Equal(pa[4].OuterXml, pb[4].OuterXml);
        Assert.Equal(pa[7].Descendants<W.Drawing>().Single().OuterXml, pb[7].Descendants<W.Drawing>().Single().OuterXml);
        Assert.Equal(pa[6].GetFirstChild<W.TableProperties>()!.OuterXml, pb[6].GetFirstChild<W.TableProperties>()!.OuterXml);
        Assert.Equal(pa[^1].OuterXml, pb[^1].OuterXml);
        // Formatting stays where it was: bold "12%", list numbering, style, hyperlink, bookmark.
        Assert.NotNull(pb[1].Descendants<W.Run>().Single(r => r.InnerText == "12%").RunProperties?.Bold);
        Assert.Equal(1, pb[3].Descendants<W.NumberingId>().Single().Val!.Value);
        Assert.Equal("Heading1", pb[0].Descendants<W.ParagraphStyleId>().Single().Val!.Value);
        Assert.Equal("our site", pb[5].Descendants<W.Hyperlink>().Single().InnerText);
        Assert.Single(pb[1].Descendants<W.BookmarkStart>());
        Assert.Equal(a.MainDocumentPart.StyleDefinitionsPart!.Styles!.OuterXml, b.MainDocumentPart.StyleDefinitionsPart!.Styles!.OuterXml);
    }

    [Fact]
    public void Word_edits_are_written_back_and_the_file_stays_valid()
    {
        var src = P("memo.docx");
        var dst = P("memo (edited).docx");
        MakeDocx(src);

        Sta(() =>
        {
            var doc = WordDoc.Load(src);
            var d = doc.Document;
            Find(d, "this quarter.").End.InsertParagraphBreak().InsertTextInRun("Added line");
            var two = Find(d, "2%").Start;                                                      // edit text inside a bold run
            new TextRange(two, two.GetPositionAtOffset(1)).Text = "5";
            Find(d, "this quarter").ApplyPropertyValue(TextElement.FontStyleProperty, FontStyles.Italic);
            Find(d, "Sales").ApplyPropertyValue(TextElement.FontSizeProperty, 20.0);            // 15 pt
            ((Paragraph)d.Blocks.FirstBlock).TextAlignment = TextAlignment.Left;                // heading was centred by its style
            Find(d, "Pens").ApplyPropertyValue(TextElement.FontWeightProperty, FontWeights.Bold);
            Find(d, "Second point").End.InsertParagraphBreak().InsertTextInRun("Third point");  // Enter at the end of a list item
            var numbered = new List { MarkerStyle = TextMarkerStyle.Decimal };
            numbered.ListItems.Add(new ListItem(new Paragraph(new Run("Step one"))));
            numbered.ListItems.Add(new ListItem(new Paragraph(new Run("Step two"))));
            d.Blocks.Add(numbered);
            doc.Save(src, dst);
        });

        var errors = Validate(dst);
        Assert.True(errors.Count == 0, Describe(errors));
        using var b = WordprocessingDocument.Open(dst, false);
        var body = b.MainDocumentPart!.Document!.Body!;
        var paras = body.Elements<W.Paragraph>().ToList();
        Assert.Equal(new[] { "Quarterly report", "Sales grew 15% this quarter.", "Added line", "First point", "Second point", "Third point",
                             "Page 1", "See our site", "Chart: ", "Step one", "Step two" },
            paras.Select(p => p.InnerText.Replace(" PAGE ", "")));

        W.Run RunWith(string text) => body.Descendants<W.Run>().SingleOrDefault(r => r.InnerText == text)
            ?? throw new Xunit.Sdk.XunitException($"no run \"{text}\" in: " + string.Join(" | ", body.Descendants<W.Run>().Select(r => r.InnerText + (r.RunProperties is { } p ? "{" + string.Join(",", p.ChildElements.Select(c => c.LocalName)) + "}" : ""))));
        Assert.NotNull(RunWith("15%").RunProperties?.Bold);                     // kept its own bold
        Assert.NotNull(RunWith("this quarter").RunProperties?.Italic);
        Assert.Null(RunWith("this quarter").RunProperties?.Bold);
        Assert.Equal("30", RunWith("Sales").RunProperties?.FontSize?.Val?.Value);
        Assert.Null(RunWith(".").RunProperties?.Italic);                         // only the selection changed
        Assert.NotNull(RunWith("Pens").RunProperties?.Bold);
        Assert.Equal("left", paras[0].ParagraphProperties?.Justification?.Val?.InnerText);
        Assert.Equal(1, paras[5].Descendants<W.NumberingId>().Single().Val!.Value);   // third bullet joins the list
        Assert.Single(body.Descendants<W.BookmarkStart>());                           // not duplicated by the split

        var numId = paras[9].Descendants<W.NumberingId>().Single().Val!.Value;
        Assert.NotEqual(1, numId);
        Assert.Equal(numId, paras[10].Descendants<W.NumberingId>().Single().Val!.Value);
        var numbering = b.MainDocumentPart.NumberingDefinitionsPart!.Numbering!;
        var absId = numbering.Elements<W.NumberingInstance>().Single(n => n.NumberID!.Value == numId).AbstractNumId!.Val!.Value;
        var level0 = numbering.Elements<W.AbstractNum>().Single(x => x.AbstractNumberId!.Value == absId).Elements<W.Level>().First();
        Assert.Equal("decimal", level0.NumberingFormat!.Val!.InnerText);

        using var a = WordprocessingDocument.Open(src, false);
        Assert.Equal(a.MainDocumentPart!.Document!.Body!.Elements<W.Paragraph>().ElementAt(4).OuterXml, paras[6].OuterXml); // the field paragraph
    }

    // ───────────────────────── Excel / CSV ─────────────────────────

    private static double Num(string display) =>
        double.Parse(display, NumberStyles.Any, CultureInfo.CurrentCulture);

    [Fact]
    public void Excel_cells_and_formulas_are_edited_and_everything_else_is_kept()
    {
        var src = P("budget.xlsx");
        var dst = P("budget (edited).xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("Budget");
            ws.Cell("A1").Value = "Item"; ws.Cell("B1").Value = "Qty"; ws.Cell("C1").Value = "Price"; ws.Cell("D1").Value = "Total";
            ws.Range("A1:D1").Style.Font.Bold = true;
            ws.Cell("A2").Value = "Pens"; ws.Cell("B2").Value = 10; ws.Cell("C2").Value = 1.5; ws.Cell("D2").FormulaA1 = "B2*C2";
            ws.Cell("A3").Value = "Paper"; ws.Cell("B3").Value = 2; ws.Cell("C3").Value = 4; ws.Cell("D3").FormulaA1 = "B3*C3";
            ws.Cell("D4").FormulaA1 = "SUM(D2:D3)";
            ws.Column("C").Style.NumberFormat.Format = "0.00";
            ws.Column("A").Width = 30;
            wb.AddWorksheet("Notes").Cell("A1").Value = "keep me";
            wb.SaveAs(src);
        }

        using (var doc = SheetDoc.Load(src))
        {
            Assert.Null(doc.ReadOnlyReason);
            Assert.Equal(["Budget", "Notes"], doc.Sheets.Select(s => s.Name));
            var t = doc.Sheets[0].Table;
            Assert.Equal("Item", t.Rows[0][0]);
            Assert.Equal(23, Num((string)t.Rows[3][3]));
            Assert.Equal("=B2*C2", doc.GetInput(0, 1, 3));
            Assert.True(t.Rows.Count >= 4 + SheetDoc.ExtraRows - 1 && t.Columns.Count >= 4 + SheetDoc.ExtraCols);

            var changed = doc.SetCell(0, 1, 1, 20.ToString(CultureInfo.CurrentCulture));     // B2 = 20 → D2 = 30, D4 = 38
            Assert.Contains(changed, c => c is { Row: 1, Col: 1 });
            Assert.Equal(30, Num(changed.Single(c => c is { Row: 1, Col: 3 }).Display));
            Assert.Equal(38, Num(changed.Single(c => c is { Row: 3, Col: 3 }).Display));
            doc.SetCell(0, 4, 3, "=D4*2");                                                      // new formula in D5
            doc.SetCell(0, 5, 0, "TRUE");
            doc.SetCell(0, 2, 0, "");                                                           // clear A3
            Assert.True(doc.Dirty);
            doc.Save(dst);
            Assert.False(doc.Dirty);
        }

        using var re = new XLWorkbook(dst);
        var s = re.Worksheet("Budget");
        Assert.Equal(20, s.Cell("B2").GetDouble());
        Assert.Equal("B2*C2", s.Cell("D2").FormulaA1);
        Assert.Equal(38, s.Cell("D4").GetDouble());
        Assert.Equal("D4*2", s.Cell("D5").FormulaA1);
        Assert.Equal(76, s.Cell("D5").GetDouble());
        Assert.True(s.Cell("A6").GetBoolean());
        Assert.True(s.Cell("A3").IsEmpty());
        Assert.True(s.Cell("B1").Style.Font.Bold);
        Assert.Equal("0.00", s.Cell("C3").Style.NumberFormat.Format);
        Assert.Equal(30, s.Column("A").Width, 1);
        Assert.Equal("keep me", re.Worksheet("Notes").Cell("A1").GetString());
    }

    [Fact]
    public void Workbook_with_a_pivot_table_opens_read_only()
    {
        var src = P("pivot.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("Data");
            ws.Cell("A1").Value = "Item"; ws.Cell("B1").Value = "Qty";
            ws.Cell("A2").Value = "Pens"; ws.Cell("B2").Value = 3;
            ws.Cell("A3").Value = "Pens"; ws.Cell("B3").Value = 4;
            var pt = wb.AddWorksheet("Pivot").PivotTables.Add("pt", wb.Worksheet("Pivot").Cell("A1"), ws.Range("A1:B3"));
            pt.RowLabels.Add("Item");
            pt.Values.Add("Qty");
            wb.SaveAs(src);
        }
        using var doc = SheetDoc.Load(src);
        Assert.Contains("pivot tables", doc.ReadOnlyReason);
        Assert.Equal("Pens", doc.Sheets[0].Table.Rows[1][0]);
        Assert.Throws<InvalidOperationException>(() => doc.SetCell(0, 0, 0, "x"));
    }

    [Fact]
    public void Csv_keeps_delimiter_quotes_encoding_and_line_endings()
    {
        var src = P("list.csv");
        var dst = P("list (edited).csv");
        File.WriteAllBytes(src, [.. new UTF8Encoding(true).GetPreamble(), .. Encoding.UTF8.GetBytes("Name;Note\r\nAna;\"x;y\"\r\nBo;\"line1\r\nline2\"\r\n")]);
        using (var doc = SheetDoc.Load(src))
        {
            Assert.True(doc.IsCsv);
            var t = doc.Sheets[0].Table;
            Assert.Equal("x;y", t.Rows[1][1]);
            Assert.Equal("line1\r\nline2", t.Rows[2][1]);
            doc.SetCell(0, 1, 1, "say \"hi\"");
            doc.SetCell(0, 3, 0, "Cy");
            doc.Save(dst);
        }
        var bytes = File.ReadAllBytes(dst);
        Assert.Equal(new UTF8Encoding(true).GetPreamble(), bytes[..3]);
        Assert.Equal("Name;Note\r\nAna;\"say \"\"hi\"\"\"\r\nBo;\"line1\r\nline2\"\r\nCy;\r\n", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
    }

    // ───────────────────────── PDF / text ─────────────────────────

    internal static void MakePdf(string path)
    {
        var content = "BT /F1 36 Tf 72 640 Td (Hello LanChat) Tj ET";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 5 0 R /Resources << /Font << /F1 6 0 R >> >> >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] >>",
            $"<< /Length {content.Length} >>\nstream\n{content}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        ];
        var sb = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(sb.Length);
            sb.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = sb.Length;
        sb.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) sb.Append($"{o:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllText(path, sb.ToString(), Encoding.ASCII);
    }

    [Fact]
    public async Task Pdf_pages_render_with_the_windows_engine()
    {
        var src = P("letter.pdf");
        MakePdf(src);
        using var pdf = await PdfDoc.LoadAsync(src);
        Assert.Equal(2, pdf.PageCount);
        Assert.Equal(816, pdf.PageSize(0).Width, 0);
        Assert.Equal(400, pdf.PageSize(1).Width, 0);
        var page = await pdf.RenderAsync(0, 600);
        // Windows renders at the screen's scale (e.g. 900 px at 150 %): at least the requested size, same shape.
        Assert.True(page.PixelWidth >= 600, page.PixelWidth.ToString());
        Assert.Equal(792.0 / 612, (double)page.PixelHeight / page.PixelWidth, 2);
        var conv = new FormatConvertedBitmap(page, PixelFormats.Bgra32, null, 0);
        var px = new byte[conv.PixelWidth * conv.PixelHeight * 4];
        conv.CopyPixels(px, conv.PixelWidth * 4, 0);
        var dark = 0;
        for (var i = 0; i < px.Length; i += 4) if (px[i] < 100 && px[i + 1] < 100 && px[i + 2] < 100) dark++;
        Assert.True(dark > 200, $"the text was not drawn ({dark} dark pixels)");

        File.WriteAllText(P("broken.pdf"), "not a pdf");
        await Assert.ThrowsAsync<DocException>(() => PdfDoc.LoadAsync(P("broken.pdf")));
    }

    [Fact]
    public void Text_keeps_encoding_and_line_endings()
    {
        var src = P("notes.txt");
        File.WriteAllText(src, "first\r\nsecond ü\r\n", new UnicodeEncoding(false, true));
        var doc = TextDoc.Load(src);
        Assert.Equal("first" + Environment.NewLine + "second ü" + Environment.NewLine, doc.Text);
        doc.Text += "third" + Environment.NewLine;
        doc.Save(P("notes2.txt"));
        Assert.Equal(new UnicodeEncoding(false, true).GetPreamble().Concat(new UnicodeEncoding(false, false).GetBytes("first\r\nsecond ü\r\nthird\r\n")),
            File.ReadAllBytes(P("notes2.txt")));

        Assert.Equal(DocKind.Word, DocTypes.Detect("a.DOCX"));
        Assert.Equal(DocKind.Csv, DocTypes.Detect("a.tsv"));
        Assert.Equal(DocKind.None, DocTypes.Detect("a.pptx"));
        Assert.Equal("Excel", DocTypes.AppName("x.xlsx"));
    }
}
