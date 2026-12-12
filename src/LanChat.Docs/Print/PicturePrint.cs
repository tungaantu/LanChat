using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LanChat.Docs.Print;

internal sealed class PdfPrintJob(PdfDoc doc, int rotation) : PrintJob
{
    public override DocumentPaginator CreatePaginator(PrintSettings settings) => new PdfPaginator(doc, settings, rotation);
}

internal sealed class ImagePrintJob(BitmapSource image, int rotation) : PrintJob
{
    public override DocumentPaginator CreatePaginator(PrintSettings settings) => new PicturePaginator(settings, 1, _ => image, rotation);
}

/// <summary>Pages that are pictures (PDF pages, images), each fitted into the printable area and centred.</summary>
public class PicturePaginator : DocumentPaginator
{
    private readonly PrintSettings _s;
    private readonly int _count;
    private readonly Func<int, BitmapSource> _render;
    private readonly int _rotation;

    public PicturePaginator(PrintSettings settings, int count, Func<int, BitmapSource> render, int rotation)
    {
        _s = settings;
        _count = count;
        _render = render;
        _rotation = ((rotation % 360) + 360) % 360;
        PageSize = settings.PageSize;
    }

    public override bool IsPageCountValid => true;
    public override int PageCount => _count;
    public override Size PageSize { get; set; }
    public override IDocumentPaginatorSource? Source => null;

    public override DocumentPage GetPage(int pageNumber)
    {
        if (pageNumber < 0 || pageNumber >= _count) return DocumentPage.Missing;
        var bmp = _render(pageNumber);
        var area = _s.Printable;
        var turned = _rotation is 90 or 270;
        double iw = turned ? bmp.Height : bmp.Width, ih = turned ? bmp.Width : bmp.Height;
        var scale = Math.Min(area.Width / iw, area.Height / ih);
        double w = iw * scale, h = ih * scale;
        var center = new Point(area.X + area.Width / 2, area.Y + area.Height / 2);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(PageSize));
            dc.PushTransform(new RotateTransform(_rotation, center.X, center.Y));
            // Drawn unrotated around the centre; the rotation turns it into place.
            double dw = turned ? h : w, dh = turned ? w : h;
            dc.DrawImage(bmp, new Rect(center.X - dw / 2, center.Y - dh / 2, dw, dh));
            dc.Pop();
        }
        return new DocumentPage(visual, PageSize, new Rect(PageSize), area);
    }
}

/// <summary>PDF pages rendered at about 200 dpi by the Windows PDF engine (off the UI thread).</summary>
public sealed class PdfPaginator : PicturePaginator
{
    public PdfPaginator(PdfDoc pdf, PrintSettings settings, int rotation)
        : base(settings, pdf.PageCount, i => Render(pdf, settings, i, rotation), rotation) { }

    private static BitmapSource Render(PdfDoc pdf, PrintSettings s, int index, int rotation)
    {
        var size = pdf.PageSize(index);
        var area = s.Printable;
        var turned = ((rotation % 360) + 360) % 360 is 90 or 270;
        double iw = turned ? size.Height : size.Width, ih = turned ? size.Width : size.Height;
        var scale = Math.Min(area.Width / iw, area.Height / ih);
        // Width of the page on paper in inches × 200 dpi.
        var px = (int)Math.Clamp(size.Width * scale / 96 * 200, 200, 4000);
        return Task.Run(() => pdf.RenderPixelsAsync(index, px)).GetAwaiter().GetResult();
    }
}
