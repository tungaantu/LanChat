using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using DW = DocumentFormat.OpenXml.Drawing.Wordprocessing;
using PIC = DocumentFormat.OpenXml.Drawing.Pictures;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace LanChat.Docs;

/// <summary>
/// A .docx shown as an editable WPF FlowDocument (for a RichTextBox).
/// <para>
/// Fidelity rules: the original package is copied and only the document body is rewritten, so styles,
/// numbering, headers/footers, footnotes, page setup and images stay as they were. Every paragraph, run,
/// table, row and cell remembers its original properties; on save only what the user visibly changed
/// (bold, italic, underline, strike-through, size, font, colour, alignment, text) is written back.
/// Paragraphs with content that can't be edited safely here (fields, tracked changes, comments, footnote
/// references, equations, content controls…) are shown read-only and written back byte-for-byte.
/// </para>
/// Must be created and used on a WPF (STA) thread.
/// </summary>
public sealed class WordDoc
{
    private sealed class ParaTag { public W.ParagraphProperties? PPr; public List<OpenXmlElement> Lead = []; }
    private sealed class RunTag { public W.RunProperties? RPr; }
    private sealed class Preserved(OpenXmlElement xml) { public OpenXmlElement Xml { get; } = xml; }
    private sealed class BreakTag(string type) { public string Type { get; } = type; }
    private sealed class LinkTag(W.Hyperlink shell) { public W.Hyperlink Shell { get; } = shell; }
    private sealed class ListTag(W.ParagraphProperties? template) { public W.ParagraphProperties? Template { get; } = template; }
    private sealed class TableTag { public W.TableProperties? TblPr; public W.TableGrid? Grid; public List<OpenXmlElement> Lead = []; }
    private sealed class RowTag { public W.TableRowProperties? TrPr; public W.TablePropertyExceptions? Ex; }
    private sealed class CellTag(W.TableCellProperties? tcPr) { public W.TableCellProperties? TcPr { get; } = tcPr; }
    /// <summary>A picture inserted in the app: written as a new image part on save.</summary>
    private sealed class NewPicture(byte[] data, PartTypeInfo type) { public byte[] Data { get; } = data; public PartTypeInfo Type { get; } = type; }

    /// <summary>
    /// Paragraph style chosen in the app ("" = the default style). An attached property rather than a lookup by object:
    /// WPF's undo and paragraph splits re-create paragraphs and copy only their local values.
    /// </summary>
    private static readonly DependencyProperty ChosenStyleProperty =
        DependencyProperty.RegisterAttached("ChosenStyle", typeof(string), typeof(WordDoc), new PropertyMetadata(null));
    /// <summary>Style definitions the document didn't have (e.g. "Heading 2"), added on save.</summary>
    private readonly List<W.Style> _newStyles = [];
    private bool _pageChanged;

    /// <summary>Page size and margins in WPF pixels (1/96 inch).</summary>
    public sealed record PageSetup(double Width, double Height, Thickness Margin)
    {
        public bool Landscape => Width > Height;
    }

    /// <summary>Paragraph styles offered in the ribbon.</summary>
    public static readonly IReadOnlyList<string> QuickStyles = ["Normal", "Title", "Heading 1", "Heading 2", "Heading 3"];

    /// <summary>Effective character formatting.</summary>
    private sealed record Fmt(bool Bold, bool Italic, bool Underline, bool Strike, double SizePt, string Color, string Font,
        string? Back, string Vert);

    private readonly Dictionary<string, W.Style> _styles = new(StringComparer.Ordinal);
    private readonly OpenXmlElement? _rDefaults, _pDefaults;
    private readonly string? _defaultPara, _minorFont, _majorFont;
    private readonly W.Numbering? _numbering;
    private readonly HashSet<string> _notes = [];

    public FlowDocument Document { get; }
    /// <summary>The document's page setup (last section).</summary>
    public PageSetup Page { get; private set; }
    /// <summary>Page width in WPF pixels.</summary>
    public double PageWidth => Page.Width;
    /// <summary>Margins for showing the page on screen (top / bottom kept small).</summary>
    public Thickness PageMargin => new(Page.Margin.Left, Math.Min(Page.Margin.Top, 64), Page.Margin.Right, Math.Min(Page.Margin.Bottom, 64));
    /// <summary>Kinds of content that are shown read-only (empty = everything is editable).</summary>
    public IReadOnlyCollection<string> ReadOnlyParts => _notes;

    private WordDoc(WordprocessingDocument doc)
    {
        var main = doc.MainDocumentPart ?? throw new DocException("This is not a valid Word document.");
        var body = main.Document?.Body ?? throw new DocException("This Word document has no body.");

        var styles = main.StyleDefinitionsPart?.Styles;
        if (styles is not null)
        {
            foreach (var s in styles.Elements<W.Style>())
                if (s.StyleId?.Value is { } id) _styles.TryAdd(id, s);
            _rDefaults = styles.DocDefaults?.RunPropertiesDefault?.RunPropertiesBaseStyle;
            _pDefaults = styles.DocDefaults?.ParagraphPropertiesDefault?.ParagraphPropertiesBaseStyle;
            _defaultPara = styles.Elements<W.Style>()
                .FirstOrDefault(s => s.Type?.InnerText == "paragraph" && s.Default?.Value == true)?.StyleId?.Value;
        }
        var fonts = main.ThemePart?.Theme?.ThemeElements?.FontScheme;
        _minorFont = fonts?.MinorFont?.LatinFont?.Typeface?.Value;
        _majorFont = fonts?.MajorFont?.LatinFont?.Typeface?.Value;
        _numbering = main.NumberingDefinitionsPart?.Numbering;

        var sect = body.Elements<W.SectionProperties>().LastOrDefault();
        var size = sect?.GetFirstChild<W.PageSize>();
        var m = sect?.GetFirstChild<W.PageMargin>();
        Page = new PageSetup(
            (size?.Width?.Value ?? 12240) / 15.0, (size?.Height?.Value ?? 15840) / 15.0,
            new Thickness((m?.Left?.Value ?? 1440) / 15.0, Math.Abs(m?.Top?.Value ?? 1440) / 15.0,
                (m?.Right?.Value ?? 1440) / 15.0, Math.Abs(m?.Bottom?.Value ?? 1440) / 15.0));

        var baseFmt = ResolveRun(_defaultPara, null, null);
        Document = new FlowDocument
        {
            PageWidth = PageWidth, PagePadding = PageMargin, ColumnWidth = 100000,
            FontFamily = new FontFamily(baseFmt.Font), FontSize = Px(baseFmt.SizePt),
            TextAlignment = TextAlignment.Left, Background = Brushes.White,
        };
        ConvertBlocks(body.ChildElements, Document.Blocks, main);
        if (Document.Blocks.Count == 0) Document.Blocks.Add(new Paragraph());
    }

    public static WordDoc Load(string path)
    {
        try
        {
            using var doc = WordprocessingDocument.Open(path, false);
            return new WordDoc(doc);
        }
        catch (DocException) { throw; }
        catch (Exception ex) when (ex is OpenXmlPackageException or FileFormatException or InvalidDataException or IOException)
        {
            throw new DocException(File.ReadAllBytes(path) is [0xD0, 0xCF, ..]
                ? "This document is password-protected or in the old .doc format. Open it in Word."
                : "This document could not be read (" + ex.Message + ")", ex);
        }
    }

    private static double Px(double pt) => pt * 96 / 72;

    // ───────────────────────── styles ─────────────────────────

    private IEnumerable<W.Style> Chain(string? styleId)
    {
        var seen = new HashSet<string>();
        var list = new List<W.Style>();
        while (styleId is not null && seen.Add(styleId) && _styles.TryGetValue(styleId, out var s))
        {
            list.Add(s);
            styleId = s.BasedOn?.Val?.Value;
        }
        list.Reverse();
        return list;
    }

    private Fmt ResolveRun(string? paraStyle, string? charStyle, OpenXmlElement? direct)
    {
        var f = new Fmt(false, false, false, false, 10, "000000", "Times New Roman", null, "baseline");
        f = ApplyRun(f, _rDefaults);
        foreach (var s in Chain(paraStyle)) f = ApplyRun(f, s.StyleRunProperties);
        foreach (var s in Chain(charStyle)) f = ApplyRun(f, s.StyleRunProperties);
        return ApplyRun(f, direct);
    }

    private static bool On(OpenXmlElement? e) => e is W.OnOffType o && (o.Val is null || o.Val.Value);

    private Fmt ApplyRun(Fmt f, OpenXmlElement? rPr)
    {
        if (rPr is null) return f;
        foreach (var e in rPr.ChildElements)
        {
            f = e switch
            {
                W.Bold => f with { Bold = On(e) },
                W.Italic => f with { Italic = On(e) },
                W.Strike => f with { Strike = On(e) },
                W.Underline u => f with { Underline = u.Val is null || u.Val.InnerText != "none" },
                W.FontSize sz when double.TryParse(sz.Val?.Value, out var half) => f with { SizePt = half / 2 },
                W.Color c when c.Val?.Value is { Length: 6 } hex => f with { Color = hex.ToUpperInvariant() },
                W.Color c when c.Val?.Value == "auto" => f with { Color = "000000" },
                W.RunFonts rf when FontOf(rf) is { } font => f with { Font = font },
                W.Highlight h when Highlight(h.Val?.InnerText) is { } back => f with { Back = back },
                W.Shading sh when sh.Fill?.Value is { Length: 6 } fill => f with { Back = fill.ToUpperInvariant() },
                W.VerticalTextAlignment v => f with { Vert = v.Val?.InnerText ?? "baseline" },
                _ => f,
            };
        }
        return f;
    }

    private string? FontOf(W.RunFonts rf)
    {
        if (rf.Ascii?.Value is { Length: > 0 } a) return a;
        if (rf.HighAnsi?.Value is { Length: > 0 } h) return h;
        var theme = rf.AsciiTheme?.InnerText ?? rf.HighAnsiTheme?.InnerText;
        if (theme is null) return null;
        return theme.StartsWith("major", StringComparison.Ordinal) ? _majorFont : _minorFont;
    }

    private static readonly Dictionary<string, string> HighlightNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FFFF00"] = "yellow", ["00FF00"] = "green", ["00FFFF"] = "cyan", ["FF00FF"] = "magenta", ["0000FF"] = "blue",
        ["FF0000"] = "red", ["000080"] = "darkBlue", ["008080"] = "darkCyan", ["008000"] = "darkGreen", ["800080"] = "darkMagenta",
        ["800000"] = "darkRed", ["808000"] = "darkYellow", ["808080"] = "darkGray", ["C0C0C0"] = "lightGray", ["000000"] = "black",
    };

    private static string? Highlight(string? name) => name switch
    {
        "yellow" => "FFFF00", "green" => "00FF00", "cyan" => "00FFFF", "magenta" => "FF00FF", "blue" => "0000FF",
        "red" => "FF0000", "darkBlue" => "000080", "darkCyan" => "008080", "darkGreen" => "008000",
        "darkMagenta" => "800080", "darkRed" => "800000", "darkYellow" => "808000", "darkGray" => "808080",
        "lightGray" => "C0C0C0", "black" => "000000", "white" => "FFFFFF", _ => null,
    };

    private sealed record ParaFmt(string Jc, double Before, double After, double Left, double Right, double First, double Line, string LineRule,
        int NumId, int Ilvl);

    private ParaFmt ResolvePara(string? styleId, W.ParagraphProperties? direct)
    {
        var f = new ParaFmt("left", 0, 0, 0, 0, 0, 240, "auto", 0, 0);
        f = ApplyPara(f, _pDefaults);
        foreach (var s in Chain(styleId)) f = ApplyPara(f, s.StyleParagraphProperties);
        return ApplyPara(f, direct);
    }

    private static double Twips(StringValue? v) => double.TryParse(v?.Value, out var d) ? d : 0;

    private static ParaFmt ApplyPara(ParaFmt f, OpenXmlElement? pPr)
    {
        if (pPr is null) return f;
        foreach (var e in pPr.ChildElements)
        {
            switch (e)
            {
                case W.Justification j when j.Val?.InnerText is { } jc: f = f with { Jc = jc }; break;
                case W.SpacingBetweenLines sp:
                    if (sp.Before is not null) f = f with { Before = Twips(sp.Before) };
                    if (sp.After is not null) f = f with { After = Twips(sp.After) };
                    if (sp.Line is not null) f = f with { Line = Twips(sp.Line), LineRule = sp.LineRule?.InnerText ?? "auto" };
                    break;
                case W.Indentation ind:
                    if ((ind.Left ?? ind.Start) is { } l) f = f with { Left = Twips(l) };
                    if ((ind.Right ?? ind.End) is { } r) f = f with { Right = Twips(r) };
                    if (ind.FirstLine is not null) f = f with { First = Twips(ind.FirstLine) };
                    if (ind.Hanging is not null) f = f with { First = -Twips(ind.Hanging) };
                    break;
                case W.NumberingProperties np:
                    f = f with
                    {
                        NumId = np.NumberingId?.Val?.Value ?? f.NumId,
                        Ilvl = np.NumberingLevelReference?.Val?.Value ?? (np.NumberingId is not null ? 0 : f.Ilvl),
                    };
                    break;
            }
        }
        return f;
    }

    private static TextAlignment Align(string jc) => jc switch
    {
        "center" => TextAlignment.Center,
        "right" or "end" => TextAlignment.Right,
        "both" or "distribute" or "lowKashida" or "mediumKashida" or "highKashida" or "thaiDistribute" => TextAlignment.Justify,
        _ => TextAlignment.Left,
    };

    private static W.JustificationValues Jc(TextAlignment a) => a switch
    {
        TextAlignment.Center => W.JustificationValues.Center,
        TextAlignment.Right => W.JustificationValues.Right,
        TextAlignment.Justify => W.JustificationValues.Both,
        _ => W.JustificationValues.Left,
    };

    private static string? StyleOf(W.ParagraphProperties? pPr) => pPr?.ParagraphStyleId?.Val?.Value;

    // ───────────────────────── docx → FlowDocument ─────────────────────────

    private void ConvertBlocks(IEnumerable<OpenXmlElement> elements, BlockCollection target, MainDocumentPart main)
    {
        List? list = null;
        var listNum = 0;
        var lead = new List<OpenXmlElement>();
        foreach (var el in elements)
        {
            switch (el)
            {
                case W.ParagraphProperties or W.TableCellProperties or W.SectionProperties or W.ProofError:
                    continue;
                case W.BookmarkStart or W.BookmarkEnd or W.PermStart or W.PermEnd:
                    lead.Add(el.CloneNode(true));
                    continue;
                case W.Paragraph p:
                {
                    var block = ConvertParagraph(p, main);
                    if (block is Paragraph para)
                    {
                        ((ParaTag)para.Tag).Lead.AddRange(lead);
                        lead.Clear();
                        var pf = ResolvePara(StyleOf(p.ParagraphProperties) ?? _defaultPara, p.ParagraphProperties);
                        if (pf.NumId > 0)
                        {
                            if (list is null || listNum != pf.NumId)
                            {
                                list = new List
                                {
                                    MarkerStyle = Marker(pf.NumId, pf.Ilvl), Tag = new ListTag((W.ParagraphProperties?)p.ParagraphProperties?.CloneNode(true)),
                                    Margin = new Thickness(0, para.Margin.Top, 0, 0), Padding = new Thickness(28, 0, 0, 0),
                                };
                                target.Add(list);
                                listNum = pf.NumId;
                            }
                            para.Margin = new Thickness(pf.Ilvl * 24, 0, para.Margin.Right, para.Margin.Bottom);
                            para.TextIndent = 0;
                            list.ListItems.Add(new ListItem(para));
                            continue;
                        }
                    }
                    list = null;
                    target.Add(block);
                    break;
                }
                case W.Table t:
                {
                    list = null;
                    var table = ConvertTable(t, main);
                    if (table.Tag is TableTag tt) { tt.Lead.InsertRange(0, lead); lead.Clear(); }
                    target.Add(table);
                    break;
                }
                default:
                    list = null;
                    _notes.Add(el is W.SdtBlock ? "content controls (e.g. a table of contents)" : "special content");
                    target.Add(Locked(el, ResolveRun(_defaultPara, null, null)));
                    break;
            }
        }
    }

    private TextMarkerStyle Marker(int numId, int ilvl)
    {
        var inst = _numbering?.Elements<W.NumberingInstance>().FirstOrDefault(n => n.NumberID?.Value == numId);
        var absId = inst?.AbstractNumId?.Val?.Value;
        var abs = _numbering?.Elements<W.AbstractNum>().FirstOrDefault(a => a.AbstractNumberId?.Value == absId);
        var fmt = abs?.Elements<W.Level>().FirstOrDefault(l => l.LevelIndex?.Value == ilvl)?.NumberingFormat?.Val?.InnerText;
        return fmt switch
        {
            "decimal" or "decimalZero" => TextMarkerStyle.Decimal,
            "lowerLetter" => TextMarkerStyle.LowerLatin,
            "upperLetter" => TextMarkerStyle.UpperLatin,
            "lowerRoman" => TextMarkerStyle.LowerRoman,
            "upperRoman" => TextMarkerStyle.UpperRoman,
            "none" => TextMarkerStyle.None,
            _ => TextMarkerStyle.Disc,
        };
    }

    /// <summary>Why a paragraph can't be edited here (null = editable).</summary>
    private static string? LockReason(W.Paragraph p)
    {
        foreach (var e in p.Descendants())
        {
            switch (e)
            {
                case W.FieldChar or W.FieldCode or W.SimpleField:
                    return "fields (table of contents, page numbers, cross-references)";
                case W.InsertedRun or W.DeletedRun or W.MoveFromRun or W.MoveToRun or W.ParagraphPropertiesChange or W.RunPropertiesChange
                    or W.Inserted or W.Deleted or W.MoveFromRangeStart or W.MoveToRangeStart:
                    return "tracked changes";
                case W.CommentRangeStart or W.CommentRangeEnd or W.CommentReference or W.AnnotationReferenceMark:
                    return "comments";
                case W.FootnoteReference or W.EndnoteReference:
                    return "footnotes";
            }
        }
        foreach (var c in p.ChildElements)
        {
            switch (c)
            {
                case W.ParagraphProperties or W.BookmarkStart or W.BookmarkEnd or W.ProofError or W.PermStart or W.PermEnd:
                    continue;
                case W.Run r when RunOk(r):
                    continue;
                case W.Hyperlink h when h.ChildElements.All(x => x is W.ProofError || x is W.Run hr && RunOk(hr)):
                    continue;
                default:
                    return "special content (equations, text boxes, content controls)";
            }
        }
        return null;

        static bool RunOk(W.Run r) => r.ChildElements.All(x => x is W.RunProperties or W.Text or W.TabChar or W.Break or W.CarriageReturn
            or W.NoBreakHyphen or W.SoftHyphen or W.SymbolChar or W.Drawing or W.LastRenderedPageBreak);
    }

    private static string VisibleText(OpenXmlElement el)
    {
        var sb = new StringBuilder();
        foreach (var e in el.Descendants())
        {
            switch (e)
            {
                case W.Text t: sb.Append(t.Text); break;
                case W.TabChar: sb.Append('\t'); break;
                case W.Break or W.CarriageReturn: sb.Append('\n'); break;
                case W.Paragraph when sb.Length > 0 && sb[^1] != '\n': sb.Append('\n'); break;
            }
        }
        return sb.ToString().TrimEnd('\n');
    }

    private static Brush BrushOf(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex));
        b.Freeze();
        return b;
    }

    private Block Locked(OpenXmlElement el, Fmt f, Thickness? margin = null)
    {
        var text = VisibleText(el);
        var tb = new TextBlock
        {
            Text = text.Length > 0 ? text : "[object]", TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily(f.Font), FontSize = Px(f.SizePt), Foreground = BrushOf("3B4A54"),
            Background = BrushOf("EEF3F6"), Padding = new Thickness(4, 2, 4, 2),
            ToolTip = "Shown read-only: edit this part in Word. It is kept exactly as it is when you save.",
        };
        return new BlockUIContainer(tb) { Tag = new Preserved(el.CloneNode(true)), Margin = margin ?? new Thickness(0, 2, 0, 6) };
    }

    private static void ApplyFmt(TextElement el, Fmt f)
    {
        el.FontWeight = f.Bold ? FontWeights.Bold : FontWeights.Normal;
        el.FontStyle = f.Italic ? FontStyles.Italic : FontStyles.Normal;
        el.FontSize = Px(f.SizePt);
        el.FontFamily = new FontFamily(f.Font);
        el.Foreground = BrushOf(f.Color);
        if (el is Inline inl)
        {
            if (f.Underline || f.Strike)
            {
                var deco = new TextDecorationCollection();
                if (f.Underline) deco.Add(TextDecorations.Underline);
                if (f.Strike) deco.Add(TextDecorations.Strikethrough);
                inl.TextDecorations = deco;
            }
            if (f.Back is { } back) inl.Background = BrushOf(back);
            if (f.Vert == "superscript") inl.BaselineAlignment = BaselineAlignment.Superscript;
            else if (f.Vert == "subscript") inl.BaselineAlignment = BaselineAlignment.Subscript;
        }
    }

    private Block ConvertParagraph(W.Paragraph p, MainDocumentPart main)
    {
        var pPr = p.ParagraphProperties;
        var styleId = StyleOf(pPr) ?? _defaultPara;
        var pf = ResolvePara(styleId, pPr);
        var margin = new Thickness(pf.Left / 15, pf.Before / 15, pf.Right / 15, pf.After / 15);
        var baseFmt = ResolveRun(styleId, null, null);
        if (LockReason(p) is { } why)
        {
            _notes.Add(why);
            return Locked(p, baseFmt, margin);
        }

        var para = new Paragraph
        {
            Tag = new ParaTag { PPr = (W.ParagraphProperties?)pPr?.CloneNode(true) },
            Margin = margin, TextIndent = pf.First / 15, TextAlignment = Align(pf.Jc),
        };
        ApplyFmt(para, baseFmt);
        if (pf.LineRule == "auto" && pf.Line > 250) para.LineHeight = Px(baseFmt.SizePt) * 1.2 * pf.Line / 240;
        else if (pf.LineRule is "exact" or "atLeast" && pf.Line > 0) para.LineHeight = pf.Line / 15;

        foreach (var c in p.ChildElements)
        {
            switch (c)
            {
                case W.Run r:
                    AddRun(para.Inlines, r, styleId, main);
                    break;
                case W.Hyperlink h:
                {
                    var link = new Hyperlink { Tag = new LinkTag((W.Hyperlink)h.CloneNode(false)), Foreground = BrushOf("0563C1") };
                    if (h.Id?.Value is { } rid && main.HyperlinkRelationships.FirstOrDefault(x => x.Id == rid) is { } rel)
                    {
                        link.NavigateUri = rel.Uri;
                        link.ToolTip = rel.Uri.ToString();
                    }
                    foreach (var r in h.Elements<W.Run>()) AddRun(link.Inlines, r, styleId, main);
                    para.Inlines.Add(link);
                    break;
                }
                case W.BookmarkStart or W.BookmarkEnd or W.PermStart or W.PermEnd:
                    ((ParaTag)para.Tag).Lead.Add(c.CloneNode(true));
                    break;
            }
        }
        return para;
    }

    private void AddRun(InlineCollection target, W.Run r, string? styleId, MainDocumentPart main)
    {
        var rPr = r.RunProperties;
        var fmt = ResolveRun(styleId, rPr?.RunStyle?.Val?.Value, rPr);
        var tag = new RunTag { RPr = (W.RunProperties?)rPr?.CloneNode(true) };
        var sb = new StringBuilder();
        void Flush()
        {
            if (sb.Length == 0) return;
            var run = new Run(sb.ToString()) { Tag = tag };
            ApplyFmt(run, fmt);
            target.Add(run);
            sb.Clear();
        }
        foreach (var c in r.ChildElements)
        {
            switch (c)
            {
                case W.Text t: sb.Append(t.Text); break;
                case W.TabChar: sb.Append('\t'); break;
                case W.NoBreakHyphen: sb.Append('‑'); break;
                case W.SoftHyphen: sb.Append('­'); break;
                case W.Break br when br.Type?.InnerText is "page" or "column":
                {
                    Flush();
                    var mark = new TextBlock
                    {
                        Text = br.Type.InnerText == "page" ? "──── page break ────" : "──── column break ────",
                        Foreground = BrushOf("8696A0"), FontSize = 11, Margin = new Thickness(4, 0, 4, 0),
                    };
                    target.Add(new InlineUIContainer(mark) { Tag = new Preserved(KeepRun(rPr, br)) });
                    break;
                }
                case W.Break:
                    Flush();
                    target.Add(new LineBreak { Tag = new BreakTag("textWrapping") });
                    break;
                case W.CarriageReturn:
                    Flush();
                    target.Add(new LineBreak { Tag = new BreakTag("textWrapping") });
                    break;
                case W.SymbolChar sym:
                {
                    Flush();
                    var ch = int.TryParse(sym.Char?.Value, System.Globalization.NumberStyles.HexNumber, null, out var code) ? (char)code : '?';
                    var tb = new TextBlock { Text = ch.ToString(), FontFamily = new FontFamily(sym.Font?.Value ?? fmt.Font), FontSize = Px(fmt.SizePt) };
                    target.Add(new InlineUIContainer(tb) { Tag = new Preserved(KeepRun(rPr, sym)) });
                    break;
                }
                case W.Drawing d:
                    Flush();
                    target.Add(new InlineUIContainer(DrawingElement(d, main))
                    {
                        Tag = new Preserved(KeepRun(rPr, d)),
                        BaselineAlignment = BaselineAlignment.Bottom,
                    });
                    break;
            }
        }
        Flush();
    }

    private static W.Run KeepRun(W.RunProperties? rPr, OpenXmlElement content) =>
        rPr is null ? new W.Run(content.CloneNode(true)) : new W.Run(rPr.CloneNode(true), content.CloneNode(true));

    private static UIElement DrawingElement(W.Drawing d, MainDocumentPart main)
    {
        var ext = d.Descendants<DW.Extent>().FirstOrDefault();
        var w = Math.Clamp((ext?.Cx?.Value ?? 952500) / 9525.0, 8, 2000);
        var h = Math.Clamp((ext?.Cy?.Value ?? 952500) / 9525.0, 8, 3000);
        try
        {
            if (d.Descendants<A.Blip>().FirstOrDefault()?.Embed?.Value is { } id && main.GetPartById(id) is ImagePart part)
            {
                using var s = part.GetStream(FileMode.Open, FileAccess.Read);
                var ms = new MemoryStream();
                s.CopyTo(ms);
                ms.Position = 0;
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                return new Image { Source = bmp, Width = w, Height = h, Stretch = Stretch.Fill };
            }
        }
        catch { /* EMF/WMF or damaged picture: placeholder below */ }
        return new Border
        {
            Width = w, Height = h, Background = BrushOf("EEF3F6"), BorderBrush = BrushOf("C8D1D6"), BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = "[picture / shape]", Foreground = BrushOf("667781"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
    }

    private Block ConvertTable(W.Table t, MainDocumentPart main)
    {
        if (t.ChildElements.Any(c => c is not (W.TableProperties or W.TableGrid or W.TableRow or W.BookmarkStart or W.BookmarkEnd or W.ProofError))
            || t.Elements<W.TableRow>().Any(r => r.ChildElements.Any(c => c is not (W.TableRowProperties or W.TablePropertyExceptions or W.TableCell))))
        {
            _notes.Add("special content (equations, text boxes, content controls)");
            return Locked(t, ResolveRun(_defaultPara, null, null));
        }
        var tag = new TableTag
        {
            TblPr = (W.TableProperties?)t.GetFirstChild<W.TableProperties>()?.CloneNode(true),
            Grid = (W.TableGrid?)t.GetFirstChild<W.TableGrid>()?.CloneNode(true),
        };
        foreach (var b in t.ChildElements.Where(c => c is W.BookmarkStart or W.BookmarkEnd)) tag.Lead.Add(b.CloneNode(true));
        var table = new Table { CellSpacing = 0, Tag = tag, Margin = new Thickness(0, 4, 0, 10) };
        foreach (var col in tag.Grid?.Elements<W.GridColumn>() ?? [])
            table.Columns.Add(new TableColumn { Width = new GridLength(Math.Max(Twips(col.Width) / 15, 12)) });
        var group = new TableRowGroup();
        table.RowGroups.Add(group);
        foreach (var tr in t.Elements<W.TableRow>())
        {
            var row = new TableRow
            {
                Tag = new RowTag
                {
                    TrPr = (W.TableRowProperties?)tr.TableRowProperties?.CloneNode(true),
                    Ex = (W.TablePropertyExceptions?)tr.TablePropertyExceptions?.CloneNode(true),
                },
            };
            foreach (var tc in tr.Elements<W.TableCell>())
            {
                var tcPr = tc.TableCellProperties;
                var cell = new TableCell
                {
                    Tag = new CellTag((W.TableCellProperties?)tcPr?.CloneNode(true)),
                    BorderBrush = BrushOf("BFBFBF"), BorderThickness = new Thickness(0.5), Padding = new Thickness(5, 2, 5, 2),
                    ColumnSpan = Math.Max(tcPr?.GridSpan?.Val?.Value ?? 1, 1),
                };
                if (tcPr?.Shading?.Fill?.Value is { Length: 6 } fill) cell.Background = BrushOf(fill);
                ConvertBlocks(tc.ChildElements, cell.Blocks, main);
                if (cell.Blocks.Count == 0) cell.Blocks.Add(new Paragraph());
                row.Cells.Add(cell);
            }
            group.Rows.Add(row);
        }
        return table;
    }

    // ───────────────────────── FlowDocument → docx ─────────────────────────

    private sealed class SaveCtx(MainDocumentPart main)
    {
        public MainDocumentPart Main { get; } = main;
        public HashSet<object> Used { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<List, int> NewLists { get; } = new(ReferenceEqualityComparer.Instance);
        public uint NextId { get; set; } = 1;
    }

    /// <summary>
    /// Writes the edited document to <paramref name="destination"/>: a copy of <paramref name="source"/> (the file
    /// this document was loaded from) whose body is replaced. The source is never modified.
    /// </summary>
    public void Save(string source, string destination)
    {
        var tmp = destination + ".part";
        try
        {
            File.Copy(source, tmp, true);
            File.SetAttributes(tmp, FileAttributes.Normal);
            using (var doc = WordprocessingDocument.Open(tmp, true))
            {
                var main = doc.MainDocumentPart!;
                var body = main.Document!.Body!;
                var sect = (W.SectionProperties?)body.Elements<W.SectionProperties>().LastOrDefault()?.CloneNode(true);
                var ctx = new SaveCtx(main) { NextId = MaxDrawingId(main) + 1 };
                body.RemoveAllChildren();
                foreach (var b in Document.Blocks) EmitBlock(b, body, ctx);
                if (!body.ChildElements.Any() || body.LastChild is W.Table) body.Append(new W.Paragraph());
                if (_pageChanged) WritePage(sect ??= new W.SectionProperties());
                if (sect is not null) body.Append(sect);
                WriteNewStyles(main);
                main.Document.Save();
            }
            File.Move(tmp, destination, true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private void EmitBlock(Block b, OpenXmlElement parent, SaveCtx ctx)
    {
        switch (b)
        {
            case Paragraph p: parent.Append(EmitParagraph(p, ctx, null, 0)); break;
            case List l: EmitList(l, parent, ctx, 0); break;
            case Table t: parent.Append(EmitTable(t, ctx)); break;
            case Section s: foreach (var c in s.Blocks) EmitBlock(c, parent, ctx); break;
            case BlockUIContainer { Tag: Preserved keep }: parent.Append(keep.Xml.CloneNode(true)); break;
            case BlockUIContainer { Child: Image img } when PictureRun(img, null, ctx) is { } run: parent.Append(new W.Paragraph(run)); break;
        }
    }

    private void EmitList(List l, OpenXmlElement parent, SaveCtx ctx, int level)
    {
        foreach (var item in l.ListItems)
            foreach (var b in item.Blocks)
            {
                if (b is Paragraph p) parent.Append(EmitParagraph(p, ctx, l, level));
                else if (b is List nested) EmitList(nested, parent, ctx, level + 1);
                else EmitBlock(b, parent, ctx);
            }
    }

    private int NumIdFor(List l, SaveCtx ctx, out W.ParagraphProperties? template)
    {
        template = (l.Tag as ListTag)?.Template;
        if (template is not null && ResolvePara(StyleOf(template) ?? _defaultPara, template).NumId is > 0 and var id) return id;
        template = null;
        if (ctx.NewLists.TryGetValue(l, out var made)) return made;

        var part = ctx.Main.NumberingDefinitionsPart ?? ctx.Main.AddNewPart<NumberingDefinitionsPart>();
        part.Numbering ??= new W.Numbering();
        var numbering = part.Numbering;
        var absId = numbering.Elements<W.AbstractNum>().Select(a => a.AbstractNumberId?.Value ?? 0).DefaultIfEmpty(-1).Max() + 1;
        var numId = numbering.Elements<W.NumberingInstance>().Select(n => n.NumberID?.Value ?? 0).DefaultIfEmpty(0).Max() + 1;
        var bullet = l.MarkerStyle is TextMarkerStyle.Disc or TextMarkerStyle.Circle or TextMarkerStyle.Square or TextMarkerStyle.Box or TextMarkerStyle.None;
        var abs = new W.AbstractNum { AbstractNumberId = absId };
        abs.Append(new W.MultiLevelType { Val = W.MultiLevelValues.HybridMultilevel });
        for (var lvl = 0; lvl < 9; lvl++)
        {
            var fmt = bullet ? W.NumberFormatValues.Bullet : (lvl % 3) switch
            {
                0 => l.MarkerStyle switch
                {
                    TextMarkerStyle.LowerLatin => W.NumberFormatValues.LowerLetter,
                    TextMarkerStyle.UpperLatin => W.NumberFormatValues.UpperLetter,
                    TextMarkerStyle.LowerRoman => W.NumberFormatValues.LowerRoman,
                    TextMarkerStyle.UpperRoman => W.NumberFormatValues.UpperRoman,
                    _ => W.NumberFormatValues.Decimal,
                },
                1 => W.NumberFormatValues.LowerLetter,
                _ => W.NumberFormatValues.LowerRoman,
            };
            abs.Append(new W.Level(
                new W.StartNumberingValue { Val = 1 },
                new W.NumberingFormat { Val = fmt },
                new W.LevelText { Val = bullet ? (lvl % 3) switch { 0 => "•", 1 => "◦", _ => "▪" } : $"%{lvl + 1}." },
                new W.LevelJustification { Val = W.LevelJustificationValues.Left },
                new W.PreviousParagraphProperties(new W.Indentation { Left = (720 * (lvl + 1)).ToString(), Hanging = "360" }))
            { LevelIndex = lvl });
        }
        var anchor = (OpenXmlElement?)numbering.Elements<W.AbstractNum>().LastOrDefault() ?? numbering.Elements<W.NumberingPictureBullet>().LastOrDefault();
        if (anchor is not null) anchor.InsertAfterSelf(abs); else numbering.PrependChild(abs);
        var num = new W.NumberingInstance(new W.AbstractNumId { Val = absId }) { NumberID = numId };
        if (numbering.Elements<W.NumberingInstance>().LastOrDefault() is { } lastNum) lastNum.InsertAfterSelf(num);
        else abs.InsertAfterSelf(num);
        ctx.NewLists[l] = numId;
        return numId;
    }

    private W.Paragraph EmitParagraph(Paragraph p, SaveCtx ctx, List? list, int level)
    {
        var tag = p.Tag as ParaTag;
        var pPr = (W.ParagraphProperties?)tag?.PPr?.CloneNode(true) ?? new W.ParagraphProperties();
        if (p.ReadLocalValue(ChosenStyleProperty) is string chosen)
        {
            pPr.ParagraphStyleId = chosen.Length == 0 || chosen == _defaultPara ? null : new W.ParagraphStyleId { Val = chosen };
            // Spacing / keep-with-next etc. now come from the new style.
            pPr.SpacingBetweenLines = null;
        }
        var styleId = StyleOf(pPr) ?? _defaultPara;
        var styleFmt = ResolvePara(styleId, null);
        var shown = ResolvePara(styleId, pPr);

        if (list is not null)
        {
            if (shown.NumId <= 0 || tag is null)
            {
                var numId = NumIdFor(list, ctx, out var template);
                if (tag is null && template?.ParagraphStyleId is { } ps) pPr.ParagraphStyleId = (W.ParagraphStyleId)ps.CloneNode(true);
                pPr.NumberingProperties = new W.NumberingProperties(
                    new W.NumberingLevelReference { Val = Math.Max(level, template is null ? level : shown.Ilvl) },
                    new W.NumberingId { Val = numId });
            }
        }
        else if (shown.NumId > 0)
        {
            // Taken out of a list by the user.
            pPr.NumberingProperties = styleFmt.NumId > 0 ? new W.NumberingProperties(new W.NumberingId { Val = 0 }) : null;
        }

        var jcShown = Align((pPr.Justification?.Val?.InnerText) ?? styleFmt.Jc);
        if (jcShown != p.TextAlignment)
            pPr.Justification = Align(styleFmt.Jc) == p.TextAlignment ? null : new W.Justification { Val = Jc(p.TextAlignment) };

        // Line spacing: compare what is shown with what the properties give (works for split paragraphs too).
        var shownNow = ResolvePara(styleId, pPr);
        double? want = double.IsNaN(p.LineHeight) ? null : p.LineHeight / Math.Max(p.FontSize * 1.2, 1);
        double? had = shownNow.LineRule == "auto" ? (shownNow.Line > 250 ? shownNow.Line / 240 : null) : null;
        var exact = shownNow.LineRule is "exact" or "atLeast" && shownNow.Line > 0;
        var lineChanged = exact
            ? double.IsNaN(p.LineHeight) || Math.Abs(p.LineHeight - shownNow.Line / 15) > 0.5
            : want is null != had is null || want is { } w0 && had is { } h0 && Math.Abs(w0 - h0) > 0.02;
        if (lineChanged)
        {
            var sp = pPr.SpacingBetweenLines ??= new W.SpacingBetweenLines();
            sp.Line = ((int)Math.Round((want ?? 1.0) * 240)).ToString();
            sp.LineRule = W.LineSpacingRuleValues.Auto;
        }

        // Left indent changed with Increase / Decrease indent (lists keep their numbering indents).
        if (list is null && Math.Abs(p.Margin.Left - shownNow.Left / 15) > 1)
        {
            var ind = pPr.Indentation ??= new W.Indentation();
            ind.Start = null;
            ind.Left = ((int)Math.Round(Math.Max(0, p.Margin.Left) * 15)).ToString();
        }

        var wp = new W.Paragraph();
        if (pPr.HasChildren) wp.Append(pPr);
        if (tag is not null && ctx.Used.Add(tag)) foreach (var x in tag.Lead) wp.Append(x.CloneNode(true));
        EmitInlines(p.Inlines, wp, styleId, ctx);
        return wp;
    }

    private void EmitInlines(InlineCollection inlines, OpenXmlElement parent, string? styleId, SaveCtx ctx)
    {
        foreach (var inl in inlines)
        {
            switch (inl)
            {
                case Run r:
                    EmitRun(r, parent, styleId);
                    break;
                case LineBreak lb:
                {
                    var wr = new W.Run();
                    var rPr = BuildRPr(lb, styleId);
                    if (rPr.HasChildren) wr.Append(rPr);
                    var type = (lb.Tag as BreakTag)?.Type;
                    wr.Append(type switch
                    {
                        "page" => new W.Break { Type = W.BreakValues.Page },
                        "column" => new W.Break { Type = W.BreakValues.Column },
                        _ => new W.Break(),
                    });
                    parent.Append(wr);
                    break;
                }
                case Hyperlink h:
                {
                    W.Hyperlink? wl = null;
                    if (h.Tag is LinkTag lt) wl = (W.Hyperlink)lt.Shell.CloneNode(false);
                    else if (h.NavigateUri is { IsAbsoluteUri: true } uri)
                        wl = new W.Hyperlink { Id = ctx.Main.AddHyperlinkRelationship(uri, true).Id };
                    if (wl is null) { EmitInlines(h.Inlines, parent, styleId, ctx); break; }
                    EmitInlines(h.Inlines, wl, styleId, ctx);
                    if (wl.HasChildren) parent.Append(wl);
                    break;
                }
                case Span s:
                    EmitInlines(s.Inlines, parent, styleId, ctx);
                    break;
                case InlineUIContainer { Tag: NewPicture np, Child: Image npImg } when PictureRun(npImg, np, ctx) is { } npRun:
                    parent.Append(npRun);
                    break;
                case InlineUIContainer { Tag: null, Child: Image pasted } when PictureRun(pasted, null, ctx) is { } pastedRun:
                    parent.Append(pastedRun);
                    break;
                case InlineUIContainer { Tag: Preserved keep }:
                    parent.Append(keep.Xml.CloneNode(true));
                    break;
            }
        }
    }

    private void EmitRun(Run r, OpenXmlElement parent, string? styleId)
    {
        var text = r.Text;
        if (string.IsNullOrEmpty(text)) return;
        var wr = new W.Run();
        var rPr = BuildRPr(r, styleId);
        if (rPr.HasChildren) wr.Append(rPr);
        var sb = new StringBuilder();
        void Flush()
        {
            if (sb.Length == 0) return;
            wr.Append(new W.Text(sb.ToString()) { Space = SpaceProcessingModeValues.Preserve });
            sb.Clear();
        }
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\t': Flush(); wr.Append(new W.TabChar()); break;
                case '‑': Flush(); wr.Append(new W.NoBreakHyphen()); break;
                case '­': Flush(); wr.Append(new W.SoftHyphen()); break;
                case '\r' or '\n' or '\v': Flush(); wr.Append(new W.Break()); break;
                case < ' ' or '￾' or '￿': break; // not allowed in XML
                default: sb.Append(ch); break;
            }
        }
        Flush();
        if (wr.ChildElements.Any(c => c is not W.RunProperties)) parent.Append(wr);
    }

    private static bool HasDecoration(TextElement el, TextDecorationLocation where)
    {
        for (DependencyObject? d = el; d is TextElement te; d = te.Parent)
        {
            var deco = te switch { Inline i => i.TextDecorations, Paragraph p => p.TextDecorations, _ => null };
            if (deco?.Any(x => x.Location == where) == true) return true;
            if (te is Paragraph) break;
        }
        return false;
    }

    private static string Hex(Brush? b) =>
        b is SolidColorBrush s ? $"{s.Color.R:X2}{s.Color.G:X2}{s.Color.B:X2}" : "000000";

    /// <summary>
    /// The run's original properties, with only the visibly changed ones rewritten; a property that now matches
    /// the style is removed rather than repeated.
    /// </summary>
    private W.RunProperties BuildRPr(Inline r, string? styleId)
    {
        var orig = (r.Tag as RunTag)?.RPr;
        var charStyle = orig?.RunStyle?.Val?.Value;
        var style = ResolveRun(styleId, charStyle, null);
        var was = ResolveRun(styleId, charStyle, orig);
        var rPr = (W.RunProperties?)orig?.CloneNode(true) ?? new W.RunProperties();

        var bold = r.FontWeight.ToOpenTypeWeight() >= 600;
        if (bold != was.Bold) rPr.Bold = bold == style.Bold ? null : bold ? new W.Bold() : new W.Bold { Val = false };
        var italic = r.FontStyle != FontStyles.Normal;
        if (italic != was.Italic) rPr.Italic = italic == style.Italic ? null : italic ? new W.Italic() : new W.Italic { Val = false };
        var under = HasDecoration(r, TextDecorationLocation.Underline);
        if (under != was.Underline)
            rPr.Underline = under == style.Underline ? null : new W.Underline { Val = under ? W.UnderlineValues.Single : W.UnderlineValues.None };
        var strike = HasDecoration(r, TextDecorationLocation.Strikethrough);
        if (strike != was.Strike) rPr.Strike = strike == style.Strike ? null : strike ? new W.Strike() : new W.Strike { Val = false };

        var pt = Math.Round(r.FontSize * 72 / 96 * 2) / 2;
        if (Math.Abs(pt - was.SizePt) > 0.25)
        {
            var same = Math.Abs(pt - style.SizePt) <= 0.25;
            var half = ((int)Math.Round(pt * 2)).ToString();
            rPr.FontSize = same ? null : new W.FontSize { Val = half };
            rPr.FontSizeComplexScript = same ? null : new W.FontSizeComplexScript { Val = half };
        }
        var font = r.FontFamily.Source.Split(',')[0].Trim();
        if (!font.Equals(was.Font, StringComparison.OrdinalIgnoreCase))
            rPr.RunFonts = font.Equals(style.Font, StringComparison.OrdinalIgnoreCase) ? null
                : new W.RunFonts { Ascii = font, HighAnsi = font, ComplexScript = font };
        var color = Hex(r.Foreground);
        if (color != was.Color && r is not { Parent: Hyperlink { Tag: LinkTag } }) rPr.Color = color == style.Color ? null : new W.Color { Val = color };
        var back = EffectiveBack(r);
        if (back != was.Back)
        {
            rPr.Highlight = null;
            rPr.Shading = null;
            if (back is null) { if (style.Back is not null) rPr.Highlight = new W.Highlight { Val = W.HighlightColorValues.None }; }
            else if (back != style.Back)
            {
                if (HighlightNames.TryGetValue(back, out var name)) rPr.Highlight = new W.Highlight { Val = new W.HighlightColorValues(name) };
                else rPr.Shading = new W.Shading { Val = W.ShadingPatternValues.Clear, Color = "auto", Fill = back };
            }
        }
        var vert = EffectiveBaseline(r) switch
        {
            BaselineAlignment.Superscript => "superscript",
            BaselineAlignment.Subscript => "subscript",
            _ => "baseline",
        };
        if (vert != was.Vert)
            rPr.VerticalTextAlignment = vert == style.Vert ? null : new W.VerticalTextAlignment
            {
                Val = vert switch { "superscript" => W.VerticalPositionValues.Superscript, "subscript" => W.VerticalPositionValues.Subscript, _ => W.VerticalPositionValues.Baseline },
            };
        return rPr;
    }

    private W.Table EmitTable(Table t, SaveCtx ctx)
    {
        var tag = t.Tag as TableTag;
        var wt = new W.Table();
        wt.Append(tag?.TblPr?.CloneNode(true) ?? new W.TableProperties(
            new W.TableWidth { Width = "0", Type = W.TableWidthUnitValues.Auto },
            new W.TableBorders(
                new W.TopBorder { Val = W.BorderValues.Single, Size = 4 }, new W.LeftBorder { Val = W.BorderValues.Single, Size = 4 },
                new W.BottomBorder { Val = W.BorderValues.Single, Size = 4 }, new W.RightBorder { Val = W.BorderValues.Single, Size = 4 },
                new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Size = 4 }, new W.InsideVerticalBorder { Val = W.BorderValues.Single, Size = 4 })));
        var rows = t.RowGroups.SelectMany(g => g.Rows).ToList();
        if (tag?.Grid is { } grid) wt.Append(grid.CloneNode(true));
        else
        {
            var n = Math.Max(1, rows.Count == 0 ? 1 : rows.Max(r => r.Cells.Sum(c => Math.Max(c.ColumnSpan, 1))));
            var usable = (PageWidth - PageMargin.Left - PageMargin.Right) * 15;
            var g = new W.TableGrid();
            for (var i = 0; i < n; i++) g.Append(new W.GridColumn { Width = ((int)(usable / n)).ToString() });
            wt.Append(g);
        }
        if (tag is not null && ctx.Used.Add(tag)) foreach (var x in tag.Lead) wt.Append(x.CloneNode(true));
        foreach (var row in rows)
        {
            var rt = row.Tag as RowTag;
            var wr = new W.TableRow();
            if (rt?.Ex is { } ex) wr.Append(ex.CloneNode(true));
            if (rt?.TrPr is { } trPr) wr.Append(trPr.CloneNode(true));
            foreach (var cell in row.Cells)
            {
                var wc = new W.TableCell();
                var tcPr = (cell.Tag as CellTag)?.TcPr?.CloneNode(true) as W.TableCellProperties
                           ?? new W.TableCellProperties(new W.TableCellWidth { Width = "0", Type = W.TableWidthUnitValues.Auto });
                if (cell.Tag is not CellTag && cell.ColumnSpan > 1) tcPr.GridSpan = new W.GridSpan { Val = cell.ColumnSpan };
                wc.Append(tcPr);
                foreach (var b in cell.Blocks) EmitBlock(b, wc, ctx);
                if (wc.LastChild is not W.Paragraph) wc.Append(new W.Paragraph());
                wr.Append(wc);
            }
            if (!wr.Elements<W.TableCell>().Any()) wr.Append(new W.TableCell(new W.Paragraph()));
            wt.Append(wr);
        }
        return wt;
    }

    // ───────────────────────── editing API (ribbon) ─────────────────────────

    private static string? EffectiveBack(Inline r)
    {
        for (DependencyObject? d = r; d is Inline i; d = i.Parent)
            if (i.Background is SolidColorBrush { Color.A: > 0 } b) return $"{b.Color.R:X2}{b.Color.G:X2}{b.Color.B:X2}";
        return null;
    }

    private static BaselineAlignment EffectiveBaseline(Inline r)
    {
        for (DependencyObject? d = r; d is Inline i; d = i.Parent)
            if (i.BaselineAlignment != BaselineAlignment.Baseline) return i.BaselineAlignment;
        return BaselineAlignment.Baseline;
    }

    private string? ParagraphStyleId(Paragraph p) =>
        p.ReadLocalValue(ChosenStyleProperty) is string id ? id : StyleOf((p.Tag as ParaTag)?.PPr) ?? _defaultPara;

    /// <summary>The style name of a paragraph ("Normal", "Heading 1", …).</summary>
    public string StyleNameOf(Paragraph p)
    {
        var id = ParagraphStyleId(p);
        if (id is null || id == _defaultPara) return "Normal";
        var name = _styles.TryGetValue(id, out var st) ? st.StyleName?.Val?.Value ?? id : id;
        return name.Length > 0 ? char.ToUpperInvariant(name[0]) + name[1..] : id;
    }

    /// <summary>Gives a paragraph one of the <see cref="QuickStyles"/> (adding the style to the document if it lacks it).</summary>
    public void ApplyStyle(Paragraph p, string name)
    {
        var id = EnsureStyle(name);
        p.SetValue(ChosenStyleProperty, id ?? _defaultPara ?? "");
        var pPr = (W.ParagraphProperties?)(p.Tag as ParaTag)?.PPr?.CloneNode(true) ?? new W.ParagraphProperties();
        pPr.ParagraphStyleId = id is null ? null : new W.ParagraphStyleId { Val = id };
        pPr.SpacingBetweenLines = null;
        var pf = ResolvePara(id ?? _defaultPara, pPr);
        var f = ResolveRun(id ?? _defaultPara, null, null);
        ApplyFmt(p, f);
        p.Margin = new Thickness(p.Margin.Left, pf.Before / 15, p.Margin.Right, pf.After / 15);
        if (pf.LineRule == "auto" && pf.Line > 250) p.LineHeight = Px(f.SizePt) * 1.2 * pf.Line / 240;
        else p.ClearValue(Paragraph.LineHeightProperty);
        foreach (var inline in Inlines(p.Inlines))
        {
            inline.ClearValue(TextElement.FontWeightProperty);
            inline.ClearValue(TextElement.FontStyleProperty);
            inline.ClearValue(TextElement.FontSizeProperty);
            inline.ClearValue(TextElement.FontFamilyProperty);
            if (inline is not Hyperlink && inline.Parent is not Hyperlink) inline.ClearValue(TextElement.ForegroundProperty);
        }
    }

    private static IEnumerable<Inline> Inlines(InlineCollection items)
    {
        foreach (var i in items)
        {
            yield return i;
            if (i is Span s) foreach (var c in Inlines(s.Inlines)) yield return c;
        }
    }

    /// <summary>Removes character formatting from a range (back to the paragraph style's look).</summary>
    public void ClearFormatting(TextRange range)
    {
        var p = range.Start.Paragraph ?? range.End.Paragraph;
        var f = ResolveRun(p is null ? _defaultPara : ParagraphStyleId(p), null, null);
        range.ApplyPropertyValue(TextElement.FontWeightProperty, f.Bold ? FontWeights.Bold : FontWeights.Normal);
        range.ApplyPropertyValue(TextElement.FontStyleProperty, f.Italic ? FontStyles.Italic : FontStyles.Normal);
        range.ApplyPropertyValue(TextElement.FontSizeProperty, Px(f.SizePt));
        range.ApplyPropertyValue(TextElement.FontFamilyProperty, new FontFamily(f.Font));
        range.ApplyPropertyValue(TextElement.ForegroundProperty, BrushOf(f.Color));
        range.ApplyPropertyValue(Inline.TextDecorationsProperty, new TextDecorationCollection());
        range.ApplyPropertyValue(TextElement.BackgroundProperty, null);
        range.ApplyPropertyValue(Inline.BaselineAlignmentProperty, BaselineAlignment.Baseline);
    }

    /// <summary>Line spacing as a multiple (1.0, 1.15, 1.5, 2.0) of a paragraph.</summary>
    public static double LineSpacingOf(Paragraph p) =>
        double.IsNaN(p.LineHeight) ? 1.0 : Math.Round(p.LineHeight / Math.Max(p.FontSize * 1.2, 1), 2);

    public static void SetLineSpacing(Paragraph p, double multiple)
    {
        if (multiple <= 1.001) p.LineHeight = double.NaN;
        else p.LineHeight = p.FontSize * 1.2 * multiple;
    }

    /// <summary>Changes the page size / orientation / margins (written to the last section on save).</summary>
    public void SetPage(PageSetup page)
    {
        Page = page;
        _pageChanged = true;
    }

    /// <summary>A picture for inserting at the caret, scaled to fit <paramref name="maxWidth"/>.</summary>
    public static InlineUIContainer CreatePicture(string path, double maxWidth, TextPointer? at = null)
    {
        var data = File.ReadAllBytes(path);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(data);
        bmp.EndInit();
        bmp.Freeze();
        PartTypeInfo type;
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".png": type = ImagePartType.Png; break;
            case ".jpg" or ".jpeg": type = ImagePartType.Jpeg; break;
            case ".gif": type = ImagePartType.Gif; break;
            case ".bmp": type = ImagePartType.Bmp; break;
            default:
                data = EncodePng(bmp);
                type = ImagePartType.Png;
                break;
        }
        double w = bmp.Width, h = bmp.Height;
        if (w > maxWidth && maxWidth > 0) { h = h * maxWidth / w; w = maxWidth; }
        var img = new Image { Source = bmp, Width = Math.Max(1, w), Height = Math.Max(1, h), Stretch = Stretch.Fill };
        var ui = at is null ? new InlineUIContainer(img) : new InlineUIContainer(img, at);
        ui.Tag = new NewPicture(data, type);
        ui.BaselineAlignment = BaselineAlignment.Bottom;
        return ui;
    }

    private static byte[] EncodePng(BitmapSource bmp)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>Whether an inline is a page break marker (printing starts a new page there).</summary>
    public static bool IsPageBreak(Inline i) =>
        i is InlineUIContainer { Tag: Preserved keep } && keep.Xml.Descendants<W.Break>().Any(b => b.Type?.InnerText == "page");

    /// <summary>Whether a block is shown read-only (kept as is on save).</summary>
    public static bool IsLocked(Block b) => b is BlockUIContainer { Tag: Preserved };

    /// <summary>A page break for inserting at the caret.</summary>
    public static InlineUIContainer CreatePageBreak(TextPointer? at = null)
    {
        var mark = new TextBlock { Text = "──── page break ────", Foreground = BrushOf("8696A0"), FontSize = 11, Margin = new Thickness(4, 0, 4, 0) };
        var ui = at is null ? new InlineUIContainer(mark) : new InlineUIContainer(mark, at);
        ui.Tag = new Preserved(new W.Run(new W.Break { Type = W.BreakValues.Page }));
        return ui;
    }

    /// <summary>An empty bordered table that fills the text width.</summary>
    public Table CreateTable(int rows, int cols)
    {
        rows = Math.Clamp(rows, 1, 100);
        cols = Math.Clamp(cols, 1, 30);
        var width = Math.Max(120, Page.Width - Page.Margin.Left - Page.Margin.Right);
        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 10) };
        for (var c = 0; c < cols; c++) table.Columns.Add(new TableColumn { Width = new GridLength(width / cols) });
        var group = new TableRowGroup();
        table.RowGroups.Add(group);
        for (var r = 0; r < rows; r++)
        {
            var row = new TableRow();
            for (var c = 0; c < cols; c++)
                row.Cells.Add(new TableCell(new Paragraph()) { BorderBrush = BrushOf("BFBFBF"), BorderThickness = new Thickness(0.5), Padding = new Thickness(5, 2, 5, 2) });
            group.Rows.Add(row);
        }
        return table;
    }

    /// <summary>A hyperlink (blue, underlined) for inserting at the caret.</summary>
    public static Hyperlink CreateLink(string text, Uri uri, TextPointer? at = null)
    {
        var run = new Run(text) { Foreground = BrushOf("0563C1") };
        var link = at is null ? new Hyperlink(run) : new Hyperlink(run, at);
        StyleLink(link, uri);
        return link;
    }

    /// <summary>Turns a range of text into a link (keeps its formatting, makes it blue and underlined).</summary>
    public static Hyperlink LinkRange(TextPointer start, TextPointer end, Uri uri)
    {
        var link = new Hyperlink(start, end);
        StyleLink(link, uri);
        foreach (var r in Inlines(link.Inlines)) if (r is Run run) run.Foreground = BrushOf("0563C1");
        return link;
    }

    private static void StyleLink(Hyperlink link, Uri uri)
    {
        link.NavigateUri = uri;
        link.ToolTip = uri.ToString();
        link.Foreground = BrushOf("0563C1");
        link.TextDecorations = TextDecorations.Underline;
    }

    /// <summary>All paragraphs of the document (in lists, tables and sections too), in order.</summary>
    public IEnumerable<Paragraph> Paragraphs() => ParagraphsIn(Document.Blocks);

    private static IEnumerable<Paragraph> ParagraphsIn(IEnumerable<Block> blocks)
    {
        foreach (var b in blocks)
        {
            switch (b)
            {
                case Paragraph p: yield return p; break;
                case List l: foreach (var i in l.ListItems) foreach (var p in ParagraphsIn(i.Blocks)) yield return p; break;
                case Section s: foreach (var p in ParagraphsIn(s.Blocks)) yield return p; break;
                case Table t:
                    foreach (var g in t.RowGroups) foreach (var r in g.Rows) foreach (var c in r.Cells) foreach (var p in ParagraphsIn(c.Blocks)) yield return p;
                    break;
            }
        }
    }

    /// <summary>Finds a paragraph style by its name ("heading 1") or id ("Heading1"); adds a Word-like definition if missing.</summary>
    private string? EnsureStyle(string name)
    {
        if (name.Equals("Normal", StringComparison.OrdinalIgnoreCase) && _defaultPara is not null) return _defaultPara;
        foreach (var (key, st) in _styles)
            if (st.Type?.InnerText == "paragraph" && string.Equals(st.StyleName?.Val?.Value, name, StringComparison.OrdinalIgnoreCase)) return key;
        var id = name.Replace(" ", "");
        if (_styles.TryGetValue(id, out var byId) && byId.Type?.InnerText == "paragraph") return id;
        if (name.Equals("Normal", StringComparison.OrdinalIgnoreCase)) return null; // no styles at all: defaults are "Normal"

        var (size, color, before, after, outline) = name.ToLowerInvariant() switch
        {
            "title" => (56, (string?)null, 0, 0, -1),
            "heading 1" => (32, "2F5496", 240, 0, 0),
            "heading 2" => (26, "2F5496", 40, 0, 1),
            _ => (24, "1F3763", 40, 0, 2),
        };
        var style = new W.Style { Type = W.StyleValues.Paragraph, StyleId = id };
        style.StyleName = new W.StyleName { Val = name.Equals("Title", StringComparison.OrdinalIgnoreCase) ? "Title" : name.ToLowerInvariant() };
        if (_defaultPara is not null)
        {
            style.BasedOn = new W.BasedOn { Val = _defaultPara };
            style.NextParagraphStyle = new W.NextParagraphStyle { Val = _defaultPara };
        }
        style.UIPriority = new W.UIPriority { Val = outline < 0 ? 10 : 9 };
        style.PrimaryStyle = new W.PrimaryStyle();
        var pPr = new W.StyleParagraphProperties();
        if (outline >= 0) { pPr.KeepNext = new W.KeepNext(); pPr.KeepLines = new W.KeepLines(); }
        pPr.SpacingBetweenLines = new W.SpacingBetweenLines { Before = before.ToString(), After = after.ToString(), Line = "240", LineRule = W.LineSpacingRuleValues.Auto };
        if (outline < 0) pPr.ContextualSpacing = new W.ContextualSpacing();
        if (outline >= 0) pPr.OutlineLevel = new W.OutlineLevel { Val = outline };
        style.StyleParagraphProperties = pPr;
        var rPr = new W.StyleRunProperties();
        rPr.RunFonts = _majorFont is not null
            ? new W.RunFonts { AsciiTheme = W.ThemeFontValues.MajorHighAnsi, HighAnsiTheme = W.ThemeFontValues.MajorHighAnsi, EastAsiaTheme = W.ThemeFontValues.MajorEastAsia, ComplexScriptTheme = W.ThemeFontValues.MajorBidi }
            : new W.RunFonts { Ascii = "Calibri Light", HighAnsi = "Calibri Light", ComplexScript = "Calibri Light" };
        if (outline == 0) rPr.Bold = new W.Bold();
        if (color is not null) rPr.Color = new W.Color { Val = color };
        if (outline < 0) rPr.Kern = new W.Kern { Val = 28 };
        rPr.FontSize = new W.FontSize { Val = size.ToString() };
        rPr.FontSizeComplexScript = new W.FontSizeComplexScript { Val = size.ToString() };
        style.StyleRunProperties = rPr;
        _styles[id] = style;
        _newStyles.Add(style);
        return id;
    }

    private void WriteNewStyles(MainDocumentPart main)
    {
        if (_newStyles.Count == 0) return;
        var part = main.StyleDefinitionsPart ?? main.AddNewPart<StyleDefinitionsPart>();
        part.Styles ??= new W.Styles();
        var have = part.Styles.Elements<W.Style>().Select(x => x.StyleId?.Value).ToHashSet();
        foreach (var st in _newStyles)
            if (have.Add(st.StyleId?.Value)) part.Styles.Append(st.CloneNode(true));
        part.Styles.Save();
    }

    private static uint MaxDrawingId(MainDocumentPart main)
    {
        uint max = 0;
        IEnumerable<OpenXmlPartRootElement?> roots = [main.Document, .. main.HeaderParts.Select(h => (OpenXmlPartRootElement?)h.Header), .. main.FooterParts.Select(f => (OpenXmlPartRootElement?)f.Footer)];
        foreach (var root in roots)
            if (root is not null)
                foreach (var dp in root.Descendants<DW.DocProperties>())
                    if (dp.Id?.Value is { } v && v > max) max = v;
        return max;
    }

    /// <summary>A run with an inline picture (a new image part).</summary>
    private static W.Run? PictureRun(Image img, NewPicture? pic, SaveCtx ctx)
    {
        byte[] data;
        PartTypeInfo type;
        if (pic is not null) { data = pic.Data; type = pic.Type; }
        else if (img.Source is BitmapSource bs) { data = EncodePng(bs); type = ImagePartType.Png; }
        else return null;
        var w = !double.IsNaN(img.Width) ? img.Width : img.ActualWidth > 0 ? img.ActualWidth : (img.Source as BitmapSource)?.Width ?? 96;
        var h = !double.IsNaN(img.Height) ? img.Height : img.ActualHeight > 0 ? img.ActualHeight : (img.Source as BitmapSource)?.Height ?? 96;
        long cx = (long)Math.Round(w * 9525), cy = (long)Math.Round(h * 9525);
        var part = ctx.Main.AddImagePart(type);
        using (var ms = new MemoryStream(data)) part.FeedData(ms);
        var relId = ctx.Main.GetIdOfPart(part);
        var id = ctx.NextId++;
        var name = "Picture " + id;
        var drawing = new W.Drawing(
            new DW.Inline(
                new DW.Extent { Cx = cx, Cy = cy },
                new DW.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                new DW.DocProperties { Id = id, Name = name },
                new DW.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoChangeAspect = true }),
                new A.Graphic(new A.GraphicData(
                    new PIC.Picture(
                        new PIC.NonVisualPictureProperties(
                            new PIC.NonVisualDrawingProperties { Id = 0U, Name = name },
                            new PIC.NonVisualPictureDrawingProperties()),
                        new PIC.BlipFill(new A.Blip { Embed = relId }, new A.Stretch(new A.FillRectangle())),
                        new PIC.ShapeProperties(
                            new A.Transform2D(new A.Offset { X = 0L, Y = 0L }, new A.Extents { Cx = cx, Cy = cy }),
                            new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle })))
                { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" }))
            { DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U });
        return new W.Run(drawing);
    }

    /// <summary>Writes <see cref="Page"/> into a section's pgSz / pgMar (header, footer and gutter distances are kept).</summary>
    private void WritePage(W.SectionProperties sect)
    {
        var size = sect.GetFirstChild<W.PageSize>();
        if (size is null)
        {
            size = new W.PageSize();
            var before = sect.ChildElements.LastOrDefault(e => e is W.HeaderReference or W.FooterReference or W.FootnoteProperties or W.EndnoteProperties or W.SectionType);
            if (before is not null) before.InsertAfterSelf(size); else sect.PrependChild(size);
        }
        size.Width = (uint)Math.Round(Page.Width * 15);
        size.Height = (uint)Math.Round(Page.Height * 15);
        size.Orient = Page.Landscape ? W.PageOrientationValues.Landscape : null;
        var m = sect.GetFirstChild<W.PageMargin>();
        if (m is null)
        {
            m = new W.PageMargin { Header = 720U, Footer = 720U, Gutter = 0U };
            size.InsertAfterSelf(m);
        }
        m.Top = (int)Math.Round(Page.Margin.Top * 15);
        m.Bottom = (int)Math.Round(Page.Margin.Bottom * 15);
        m.Left = (uint)Math.Round(Page.Margin.Left * 15);
        m.Right = (uint)Math.Round(Page.Margin.Right * 15);
        m.Header ??= 720U;
        m.Footer ??= 720U;
        m.Gutter ??= 0U;
    }
}
