using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace TeamsFast.App.Services;

/// <summary>
/// Renders a PDF held in memory with the Windows PDF renderer (Windows.Data.Pdf). Nothing is written to disk.
/// Password-protected or damaged files fail in <see cref="OpenAsync"/>.
/// </summary>
public sealed class PdfPreview
{
    private readonly PdfDocument _doc;

    // PdfDocument allows one open page at a time.
    private readonly SemaphoreSlim _pageGate = new(1, 1);

    private PdfPreview(PdfDocument doc)
    {
        _doc = doc;
    }

    public int PageCount => (int)_doc.PageCount;

    public static async Task<PdfPreview> OpenAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }

        stream.Seek(0);
        return new PdfPreview(await PdfDocument.LoadFromStreamAsync(stream));
    }

    /// <summary>Height / width of a page, so placeholders can reserve the right space before the page renders.</summary>
    public async Task<double> AspectRatioAsync(int index)
    {
        await _pageGate.WaitAsync();
        try
        {
            using var page = _doc.GetPage((uint)index);
            var size = page.Size;
            return size.Width > 0 ? size.Height / size.Width : 1.414;
        }
        finally
        {
            _pageGate.Release();
        }
    }

    /// <summary>Renders one page at <paramref name="pixelWidth"/> pixels wide into a frozen bitmap.</summary>
    public async Task<BitmapSource> RenderAsync(int index, uint pixelWidth)
    {
        byte[] data;
        await _pageGate.WaitAsync();
        try
        {
            using var page = _doc.GetPage((uint)index);
            using var stream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream, new PdfPageRenderOptions { DestinationWidth = pixelWidth });
            stream.Seek(0);
            data = new byte[stream.Size];
            using var reader = new DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(data);
            reader.DetachStream();
        }
        finally
        {
            _pageGate.Release();
        }

        using var ms = new MemoryStream(data, writable: false);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}
