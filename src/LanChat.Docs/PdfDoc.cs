using System.Windows;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace LanChat.Docs;

/// <summary>PDF pages rendered with the PDF engine built into Windows 10/11 (Windows.Data.Pdf): nothing to install or ship.</summary>
public sealed class PdfDoc : IDisposable
{
    private readonly PdfDocument _doc;
    private readonly SemaphoreSlim _gate = new(1, 1); // the engine renders one page at a time

    private PdfDoc(PdfDocument doc) => _doc = doc;

    public int PageCount => (int)_doc.PageCount;

    public static async Task<PdfDoc> LoadAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
            return new PdfDoc(await PdfDocument.LoadFromFileAsync(file));
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x8007052B))
        {
            throw new DocException("This PDF is password-protected. Open it with another app.", ex);
        }
        catch (Exception ex) when (ex is not DocException)
        {
            throw new DocException("This PDF could not be opened (" + ex.Message.Trim() + ")", ex);
        }
    }

    /// <summary>Page size in device-independent pixels (1/96 inch).</summary>
    public Size PageSize(int index)
    {
        using var page = _doc.GetPage((uint)index);
        var s = page.Dimensions.MediaBox;
        var w = page.Size.Width;
        var h = page.Size.Height;
        if (w <= 0 || h <= 0) { w = s.Width; h = s.Height; }
        return new Size(w, h);
    }

    /// <summary>Renders a page <paramref name="width"/> pixels wide (frozen, usable from any thread).</summary>
    public async Task<BitmapSource> RenderAsync(int index, double width)
    {
        await _gate.WaitAsync();
        try
        {
            using var page = _doc.GetPage((uint)index);
            using var ras = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(ras, new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Clamp(width, 16, 6000),
                BackgroundColor = global::Windows.UI.Color.FromArgb(255, 255, 255, 255),
            });
            using var ms = new MemoryStream();
            await ras.AsStreamForRead().CopyToAsync(ms);
            ms.Position = 0;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        finally { _gate.Release(); }
    }

    private double _pixelsPerUnit;

    /// <summary>
    /// Renders a page exactly <paramref name="pixelWidth"/> bitmap pixels wide (for printing). The engine's
    /// destination width is in DIPs at the system scale, so the ratio is measured once and compensated.
    /// </summary>
    public async Task<BitmapSource> RenderPixelsAsync(int index, int pixelWidth)
    {
        if (_pixelsPerUnit <= 0)
        {
            var probe = await RenderAsync(index, 100);
            _pixelsPerUnit = Math.Clamp(probe.PixelWidth / 100.0, 0.25, 8);
        }
        return await RenderAsync(index, pixelWidth / _pixelsPerUnit);
    }

    public void Dispose() => _gate.Dispose();
}
