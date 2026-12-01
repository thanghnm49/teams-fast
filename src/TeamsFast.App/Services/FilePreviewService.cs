using System.Text;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using TeamsFast.Core.Files;
using TeamsFast.Graph;

namespace TeamsFast.App.Services;

/// <summary>What the preview was asked to show: a file link (resolved through Graph) or an inline image URL.</summary>
public sealed record PreviewTarget(string Name, Uri? WebUrl, Uri? ImageUri = null, bool ImageRequiresAuthentication = false);

/// <summary>A file card's extra details once Graph has resolved its link.</summary>
public sealed record FileCardInfo(DriveItemInfo Item, BitmapSource? Thumbnail);

/// <summary>
/// Fetches files for the in-app preview. Bytes live only in a small memory LRU (never on disk unless the user saves a file),
/// failures are remembered so a card without permission does not retry on every scroll.
/// </summary>
public sealed class FilePreviewService
{
    /// <summary>Largest file the Download button fetches into memory; bigger ones open in the browser.</summary>
    public const long MaxDownloadBytes = 64L * 1024 * 1024;

    private const long MaxCacheBytes = 64L * 1024 * 1024;
    private const long MaxThumbnailBytes = 2L * 1024 * 1024;
    private const int MaxRemembered = 512;

    private readonly Func<GraphClient?> _graph;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<BytesEntry>> _bytes = new(StringComparer.Ordinal);
    private readonly LinkedList<BytesEntry> _lru = new();
    private readonly Dictionary<string, Task<FileCardInfo?>> _cards = new(StringComparer.Ordinal);
    private long _cachedBytes;

    public FilePreviewService(Func<GraphClient?> graph, ILogger<FilePreviewService> logger)
    {
        _graph = graph;
        _logger = logger;
    }

    public static FilePreviewService? Current { get; set; }

    public long CachedBytes
    {
        get
        {
            lock (_gate)
            {
                return _cachedBytes;
            }
        }
    }

    /// <summary>Resolves a file link and loads its thumbnail once; null when the file is not reachable (no scope, no access, a folder).</summary>
    public Task<FileCardInfo?> GetCardAsync(Uri webUrl)
    {
        lock (_gate)
        {
            if (_cards.TryGetValue(webUrl.AbsoluteUri, out var known))
            {
                return known;
            }

            if (_cards.Count >= MaxRemembered)
            {
                _cards.Clear();
            }

            return _cards[webUrl.AbsoluteUri] = LoadCardAsync(webUrl);
        }
    }

    public async Task<DriveItemInfo?> ResolveAsync(Uri webUrl, CancellationToken ct)
    {
        var graph = _graph();
        return graph is null ? null : await graph.ResolveSharedItemAsync(webUrl.AbsoluteUri, ct).ConfigureAwait(false);
    }

    /// <summary>The bytes to preview: the original file, or Graph's PDF rendering for Office formats. Cached in memory.</summary>
    public async Task<byte[]> GetBytesAsync(DriveItemInfo item, FilePreviewKind kind, CancellationToken ct)
    {
        var asPdf = FilePreviewPolicy.NeedsPdfConversion(kind);
        var key = $"{item.DriveId}/{item.ItemId}/{(asPdf ? "pdf" : "raw")}";
        lock (_gate)
        {
            if (_bytes.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Data;
            }
        }

        var graph = _graph() ?? throw new InvalidOperationException("Not signed in.");
        var (data, _) = await graph.DownloadDriveItemAsync(item, asPdf, FilePreviewPolicy.MaxBytes(kind), ct).ConfigureAwait(false);
        Remember(key, data);
        return data;
    }

    /// <summary>The original file for "Download" (never the PDF rendering).</summary>
    public async Task<byte[]> DownloadOriginalAsync(PreviewTarget target, DriveItemInfo? item, CancellationToken ct)
    {
        var graph = _graph() ?? throw new InvalidOperationException("Not signed in.");
        if (item is not null)
        {
            return (await graph.DownloadDriveItemAsync(item, asPdf: false, MaxDownloadBytes, ct).ConfigureAwait(false)).Bytes;
        }

        if (target.ImageUri is { } uri && target.ImageRequiresAuthentication)
        {
            return (await graph.DownloadGraphContentAsync(uri, MaxDownloadBytes, ct).ConfigureAwait(false)).Bytes;
        }

        throw new InvalidOperationException("Nothing to download.");
    }

    /// <summary>Decodes image bytes at most <paramref name="maxWidth"/> pixels wide into a frozen bitmap (never upscales).</summary>
    public static BitmapSource DecodeImage(byte[] bytes, int maxWidth)
    {
        int naturalWidth;
        using (var probe = new MemoryStream(bytes, writable: false))
        {
            naturalWidth = BitmapFrame.Create(probe, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None).PixelWidth;
        }

        using var ms = new MemoryStream(bytes, writable: false);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.StreamSource = ms;
        if (naturalWidth > maxWidth)
        {
            bmp.DecodePixelWidth = maxWidth;
        }

        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    /// <summary>Decodes text using the BOM when there is one, UTF-8 otherwise.</summary>
    public static string DecodeText(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private async Task<FileCardInfo?> LoadCardAsync(Uri webUrl)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var item = await ResolveAsync(webUrl, cts.Token).ConfigureAwait(false);
            if (item is null)
            {
                return null;
            }

            BitmapSource? thumb = null;
            if (FilePreviewPolicy.Classify(item.Name, item.MimeType) != FilePreviewKind.Unsupported
                && _graph() is { } graph
                && await graph.GetThumbnailAsync(item, "medium", MaxThumbnailBytes, cts.Token).ConfigureAwait(false) is { } t)
            {
                thumb = DecodeImage(t.Bytes, 200);
            }

            return new FileCardInfo(item, thumb);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or OperationCanceledException or NotSupportedException
            or IOException or ArgumentException or Core.Abstractions.AuthenticationRequiredException or System.Runtime.InteropServices.COMException)
        {
            _logger.LogDebug("File card lookup failed: {Kind}", ex.GetType().Name);
            return null;
        }
    }

    private void Remember(string key, byte[] data)
    {
        if (data.Length > MaxCacheBytes / 2)
        {
            return;
        }

        lock (_gate)
        {
            if (_bytes.ContainsKey(key))
            {
                return;
            }

            _bytes[key] = _lru.AddFirst(new BytesEntry(key, data));
            _cachedBytes += data.Length;
            while (_cachedBytes > MaxCacheBytes && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _bytes.Remove(last.Value.Key);
                _cachedBytes -= last.Value.Data.Length;
            }
        }
    }

    /// <summary>Forget everything (account switch / sign-out).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _bytes.Clear();
            _lru.Clear();
            _cards.Clear();
            _cachedBytes = 0;
        }
    }

    private sealed record BytesEntry(string Key, byte[] Data);
}
