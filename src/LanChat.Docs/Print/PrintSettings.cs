using System.Windows;
using System.Windows.Documents;

namespace LanChat.Docs.Print;

/// <summary>Page layout chosen in the print window. Sizes are WPF pixels (1/96 inch).</summary>
public sealed record PrintSettings
{
    public static readonly Size Letter = new(816, 1056);
    public static readonly Size A4 = new(793.7, 1122.5);

    /// <summary>Paper size in portrait.</summary>
    public Size Paper { get; init; } = Letter;
    public bool Landscape { get; init; }
    public Thickness Margin { get; init; } = new(96);
    /// <summary>Excel: shrink the columns to fit the page width.</summary>
    public bool FitWidth { get; init; }
    /// <summary>Excel: print the cell grid lines.</summary>
    public bool Gridlines { get; init; }
    /// <summary>Excel: every sheet instead of the active one.</summary>
    public bool AllSheets { get; init; }

    /// <summary>The page as printed (paper turned for landscape).</summary>
    public Size PageSize => Landscape ? new Size(Math.Max(Paper.Width, Paper.Height), Math.Min(Paper.Width, Paper.Height))
                                      : new Size(Math.Min(Paper.Width, Paper.Height), Math.Max(Paper.Width, Paper.Height));

    /// <summary>The area inside the margins.</summary>
    public Rect Printable
    {
        get
        {
            var p = PageSize;
            var w = Math.Max(48, p.Width - Margin.Left - Margin.Right);
            var h = Math.Max(48, p.Height - Margin.Top - Margin.Bottom);
            return new Rect(Math.Min(Margin.Left, p.Width - 48), Math.Min(Margin.Top, p.Height - 48), w, h);
        }
    }

    /// <summary>Margin presets in the print window (inches → pixels).</summary>
    public static IReadOnlyList<(string Name, Thickness Margin)> MarginPresets { get; } =
    [
        ("Normal (1\")", new Thickness(96)),
        ("Narrow (0.5\")", new Thickness(48)),
        ("Wide (1\" / 2\")", new Thickness(192, 96, 192, 96)),
        ("Minimal (0.25\")", new Thickness(24)),
        ("None", new Thickness(0)),
    ];
}

/// <summary>Something that can be printed: makes a paginator for the chosen settings.</summary>
public abstract class PrintJob
{
    /// <summary>Name for the print queue (the file name).</summary>
    public required string Title { get; init; }
    /// <summary>Starting settings (the document's own page setup where it has one).</summary>
    public PrintSettings Defaults { get; init; } = new();
    /// <summary>Show the Excel options (fit to width, gridlines, all sheets).</summary>
    public virtual bool IsSheet => false;
    /// <summary>Show the "all sheets" option (workbooks with more than one sheet).</summary>
    public virtual bool HasManySheets => false;

    /// <summary>Must be called on the UI thread; the paginator is used on that thread.</summary>
    public abstract DocumentPaginator CreatePaginator(PrintSettings settings);

    public static PrintJob ForWord(WordDoc doc, string title) => new WordPrintJob(doc) { Title = title, Defaults = WordPrintJob.DefaultsFor(doc) };
    public static PrintJob ForSheet(SheetDoc doc, int sheet, string title) => new SheetPrintJob(doc, sheet) { Title = title, Defaults = new PrintSettings { Margin = new Thickness(48), Gridlines = false } };
    public static PrintJob ForPdf(PdfDoc doc, string title, int rotation = 0) => new PdfPrintJob(doc, rotation) { Title = title, Defaults = new PrintSettings { Margin = new Thickness(24) } };
    public static PrintJob ForText(string text, string title) => new TextPrintJob(text) { Title = title, Defaults = new PrintSettings { Margin = new Thickness(72) } };
    public static PrintJob ForImage(System.Windows.Media.Imaging.BitmapSource image, string title, int rotation = 0) =>
        new ImagePrintJob(image, rotation) { Title = title, Defaults = new PrintSettings { Margin = new Thickness(48), Landscape = (rotation / 90 % 2 == 0 ? image.Width > image.Height : image.Height > image.Width) } };

    /// <summary>Parses "1-3, 5" into 0-based page indexes (null = invalid). Empty text = all pages.</summary>
    public static List<int>? ParseRange(string? text, int pageCount)
    {
        var list = new List<int>();
        if (string.IsNullOrWhiteSpace(text)) { for (var i = 0; i < pageCount; i++) list.Add(i); return list; }
        foreach (var part in text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOfAny(['-', '–']);
            if (dash < 0)
            {
                if (!int.TryParse(part, out var n) || n < 1 || n > pageCount) return null;
                list.Add(n - 1);
            }
            else
            {
                var a = part[..dash].Trim();
                var b = part[(dash + 1)..].Trim();
                if (!int.TryParse(a, out var from) || from < 1) return null;
                var to = b.Length == 0 ? pageCount : int.TryParse(b, out var t) ? t : -1;
                if (to < from || to > pageCount) return null;
                for (var i = from; i <= to; i++) list.Add(i - 1);
            }
        }
        return list.Count == 0 ? null : list;
    }
}

/// <summary>Prints only some pages of another paginator.</summary>
public sealed class PageRangePaginator : DocumentPaginator
{
    private readonly DocumentPaginator _inner;
    private readonly IReadOnlyList<int> _pages;

    public PageRangePaginator(DocumentPaginator inner, IReadOnlyList<int> pages)
    {
        _inner = inner;
        _pages = pages;
    }

    public override DocumentPage GetPage(int pageNumber) =>
        pageNumber >= 0 && pageNumber < _pages.Count ? _inner.GetPage(_pages[pageNumber]) : DocumentPage.Missing;

    public override bool IsPageCountValid => true;
    public override int PageCount => _pages.Count;
    public override Size PageSize { get => _inner.PageSize; set => _inner.PageSize = value; }
    public override IDocumentPaginatorSource? Source => _inner.Source;
}

/// <summary>Helpers shared by the paginators.</summary>
internal static class PrintUtil
{
    /// <summary>Pages of a paginator that computes them lazily (flow documents).</summary>
    public static int CountPages(DocumentPaginator p)
    {
        if (!p.IsPageCountValid) p.ComputePageCount();
        return p.PageCount;
    }
}
