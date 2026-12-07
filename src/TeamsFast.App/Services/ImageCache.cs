using System.Net;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using TeamsFast.Core.Html;
using TeamsFast.Graph;

namespace TeamsFast.App.Services;

/// <summary>
/// Bounded LRU cache for avatars and inline images. Images are downloaded lazily (when an element becomes visible),
/// decoded off the UI thread at display size, and frozen. Concurrency is limited to avoid bursts.
/// </summary>
public sealed class ImageCache : IDisposable
{
    private const long MaxImageBytes = 10 * 1024 * 1024;

    /// <summary>Keys remembered as "no image" (users without a photo, dead links). Cleared when it grows past this.</summary>
    private const int MaxMissingKeys = 4096;

    /// <summary>Remembered pixel sizes of inline images (a few bytes each). Cleared when it grows past this.</summary>
    private const int MaxRememberedSizes = 4096;
    private readonly Func<GraphClient?> _graph;
    private readonly ILogger _logger;
    private readonly HttpClient _anonymous;
    private readonly long _maxCacheBytes;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();
    private readonly Dictionary<string, Task<BitmapSource?>> _inflight = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Width, int Height)> _sizes = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _throttle = new(4, 4);
    private long _bytes;

    public ImageCache(Func<GraphClient?> graph, ILogger<ImageCache> logger, long maxCacheBytes = 48L * 1024 * 1024)
    {
        _graph = graph;
        _logger = logger;
        _maxCacheBytes = maxCacheBytes;
        _anonymous = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            AutomaticDecompression = DecompressionMethods.All,
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        _anonymous.DefaultRequestHeaders.UserAgent.ParseAdd("TeamsFast/0.1");
    }

    public static ImageCache? Current { get; set; }

    public bool AllowExternalImages { get; set; }

    public long CachedBytes
    {
        get
        {
            lock (_gate)
            {
                return _bytes;
            }
        }
    }

    /// <summary>"entries=120 mb=18.4 missing=40" for benchmarks (no keys or URLs).</summary>
    public string DescribeUsage()
    {
        lock (_gate)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"entries={_map.Count} mb={_bytes / 1048576.0:F1} missing={_missing.Count} sizes={_sizes.Count}");
        }
    }

    /// <summary>
    /// The decoded size (pixels, aspect ratio of the original) of an inline image that was loaded before, so a placeholder can have its final
    /// height before the picture is back in the cache. Survives eviction from the LRU.
    /// </summary>
    public bool TryGetRememberedSize(Uri uri, out (int Width, int Height) size)
    {
        lock (_gate)
        {
            return _sizes.TryGetValue(uri.AbsoluteUri, out size);
        }
    }

    public Task<BitmapSource?> GetAvatarAsync(string userId, int pixelSize)
    {
        var key = $"avatar:{userId}:{pixelSize}";
        return GetOrLoad(key, async ct =>
        {
            var graph = _graph();
            if (graph is null)
            {
                return null;
            }

            var photo = await graph.GetUserPhotoAsync(userId, pixelSize, ct).ConfigureAwait(false);
            return photo is null ? null : Decode(photo.Value.Bytes, pixelSize);
        });
    }

    public Task<BitmapSource?> GetImageAsync(Uri uri, bool requiresAuthentication, int maxWidth)
    {
        var key = $"img:{maxWidth}:{uri.AbsoluteUri}";
        return GetOrLoad(key, async ct =>
        {
            byte[] bytes;
            if (requiresAuthentication)
            {
                var graph = _graph();
                if (graph is null || !UrlPolicy.IsGraphUri(uri))
                {
                    return null;
                }

                (bytes, var type) = await graph.DownloadGraphContentAsync(uri, MaxImageBytes, ct).ConfigureAwait(false);
                if (type is not null && !type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }
            else
            {
                if (!AllowExternalImages || uri.Scheme != Uri.UriSchemeHttps)
                {
                    return null;
                }

                using var resp = await _anonymous.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode
                    || resp.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true
                    || resp.Content.Headers.ContentLength > MaxImageBytes)
                {
                    return null;
                }

                bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (bytes.Length > MaxImageBytes)
                {
                    return null;
                }
            }

            var decoded = Decode(bytes, maxWidth);
            RememberSize(uri.AbsoluteUri, decoded);
            return decoded;
        });
    }

    private void RememberSize(string key, BitmapSource image)
    {
        lock (_gate)
        {
            if (_sizes.Count >= MaxRememberedSizes && !_sizes.ContainsKey(key))
            {
                _sizes.Clear();
            }

            _sizes[key] = (image.PixelWidth, image.PixelHeight);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _sizes.Clear();
            _map.Clear();
            _lru.Clear();
            _missing.Clear();
            _bytes = 0;
        }
    }

    public void Dispose()
    {
        _anonymous.Dispose();
        _throttle.Dispose();
    }

    private Task<BitmapSource?> GetOrLoad(string key, Func<CancellationToken, Task<BitmapSource?>> loader)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return Task.FromResult<BitmapSource?>(node.Value.Image);
            }

            if (_missing.Contains(key))
            {
                return Task.FromResult<BitmapSource?>(null);
            }

            if (_inflight.TryGetValue(key, out var running))
            {
                return running;
            }

            var task = LoadAsync(key, loader);
            _inflight[key] = task;
            return task;
        }
    }

    private async Task<BitmapSource?> LoadAsync(string key, Func<CancellationToken, Task<BitmapSource?>> loader)
    {
        await _throttle.WaitAsync().ConfigureAwait(false);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var image = await Task.Run(() => loader(cts.Token), cts.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (image is null)
                {
                    if (_missing.Count >= MaxMissingKeys)
                    {
                        _missing.Clear();
                    }

                    _missing.Add(key);
                }
                else
                {
                    var size = (long)image.PixelWidth * image.PixelHeight * 4;
                    _map[key] = _lru.AddFirst(new Entry(key, image, size));
                    _bytes += size;
                    while (_bytes > _maxCacheBytes && _lru.Last is { } last)
                    {
                        _lru.RemoveLast();
                        _map.Remove(last.Value.Key);
                        _bytes -= last.Value.Size;
                    }
                }
            }

            return image;
        }
        catch (Exception ex) when (ex is HttpRequestException or GraphServiceException or OperationCanceledException
            or NotSupportedException or IOException or ArgumentException or Core.Abstractions.AuthenticationRequiredException
            or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            _logger.LogDebug("Image load failed: {Kind}", ex.GetType().Name);
            return null;
        }
        finally
        {
            lock (_gate)
            {
                _inflight.Remove(key);
            }

            _throttle.Release();
        }
    }

    private static BitmapSource Decode(byte[] bytes, int maxWidth)
    {
        int naturalWidth;
        using (var probe = new MemoryStream(bytes, writable: false))
        {
            var frame = BitmapFrame.Create(probe, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            naturalWidth = frame.PixelWidth;
        }

        if (naturalWidth <= maxWidth)
        {
            maxWidth = 0; // never upscale
        }

        using var ms = new MemoryStream(bytes, writable: false);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bmp.StreamSource = ms;
        if (maxWidth > 0)
        {
            bmp.DecodePixelWidth = maxWidth;
        }

        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private sealed record Entry(string Key, BitmapSource Image, long Size);
}
