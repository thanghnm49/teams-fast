using System.Collections.ObjectModel;
using System.Net;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TeamsFast.App.Controls;
using TeamsFast.App.Services;
using TeamsFast.Core.Files;
using TeamsFast.Graph;

namespace TeamsFast.App.ViewModels;

/// <summary>One page of a PDF / converted Office file: reserves its height up front and renders only while it is on screen.</summary>
public sealed partial class PreviewPageViewModel : ObservableObject
{
    /// <summary>Pages are shown this wide (device-independent pixels).</summary>
    public const double DisplayWidth = 760;

    private readonly Func<int, Task<BitmapSource>> _render;
    private bool _wanted;
    private bool _rendering;

    public PreviewPageViewModel(int number, double aspectRatio, Func<int, Task<BitmapSource>> render)
    {
        Number = number;
        DisplayHeight = DisplayWidth * aspectRatio;
        _render = render;
    }

    public int Number { get; }

    public double DisplayHeight { get; }

    [ObservableProperty]
    public partial BitmapSource? Image { get; set; }

    /// <summary>The page scrolled into view: render it once.</summary>
    public async Task ShowAsync()
    {
        _wanted = true;
        if (Image is not null || _rendering)
        {
            return;
        }

        _rendering = true;
        try
        {
            var bmp = await _render(Number - 1);
            if (_wanted)
            {
                Image = bmp;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.Runtime.InteropServices.COMException or IOException or NotSupportedException)
        {
            // leave the white placeholder
        }
        finally
        {
            _rendering = false;
        }
    }

    /// <summary>The page scrolled away: drop its bitmap so a long document stays light.</summary>
    public void Hide()
    {
        _wanted = false;
        Image = null;
    }
}

/// <summary>State of the in-app file preview overlay: one file at a time, loaded on demand, freed on close.</summary>
public sealed partial class FilePreviewViewModel : ObservableObject
{
    /// <summary>Pages are rendered at this pixel width (sharp on a 1080p panel, small enough to stay light).</summary>
    private const uint PagePixelWidth = 1000;

    /// <summary>A very long document lists its first pages only.</summary>
    internal const int MaxListedPages = 300;

    private readonly ILogger _logger;
    private CancellationTokenSource? _cts;
    private PreviewTarget? _target;
    private DriveItemInfo? _item;

    public FilePreviewViewModel(ILogger logger)
    {
        _logger = logger;
    }

    public ObservableCollection<PreviewPageViewModel> Pages { get; } = [];

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Subtitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImage), nameof(IsPaged), nameof(IsText))]
    public partial FilePreviewKind Kind { get; set; }

    [ObservableProperty]
    public partial BitmapSource? Image { get; set; }

    [ObservableProperty]
    public partial string? Text { get; set; }

    /// <summary>Image view: true = fit the window, false = Zoom applies.</summary>
    [ObservableProperty]
    public partial bool FitToWindow { get; set; } = true;

    [ObservableProperty]
    public partial double Zoom { get; set; } = 1;

    public bool IsImage => Kind == FilePreviewKind.Image;

    public bool IsPaged => Kind is FilePreviewKind.Pdf or FilePreviewKind.Office;

    public bool IsText => Kind == FilePreviewKind.Text;

    /// <summary>The link to open in the browser (null for inline images that have no page of their own).</summary>
    public Uri? ExternalUrl => _item?.WebUrl is { } w && Uri.TryCreate(w, UriKind.Absolute, out var u) ? u : _target?.WebUrl ?? _target?.ImageUri;

    public bool CanDownload => _target is not null && (_item is not null || _target.ImageRequiresAuthentication);

    public string SuggestedFileName => string.IsNullOrWhiteSpace(Title) ? "file" : Title;

    public void Open(PreviewTarget target)
    {
        Cancel();
        _target = target;
        _item = null;
        ResetContent();
        Title = target.Name;
        IsOpen = true;
        IsLoading = true;
        _cts = new CancellationTokenSource();
        _ = LoadAsync(target, _cts.Token);
    }

    [RelayCommand]
    private void Close()
    {
        Cancel();
        IsOpen = false;
        ResetContent();
        _target = null;
        _item = null;
    }

    [RelayCommand]
    private void OpenExternal()
    {
        if (ExternalUrl is { } url)
        {
            MessageBodyView.OpenExternal(url);
        }
    }

    /// <summary>Fetches the original file (not the PDF rendering) and writes it to <paramref name="path"/>. Returns an error message or null.</summary>
    public async Task<string?> DownloadToAsync(string path)
    {
        if (_target is null)
        {
            return "Nothing to download.";
        }

        var service = FilePreviewService.Current;
        if (service is null)
        {
            return "Not signed in.";
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var bytes = await service.DownloadOriginalAsync(_target, _item, cts.Token);
            await File.WriteAllBytesAsync(path, bytes, cts.Token);
            return null;
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
        {
            _logger.LogInformation("Download failed: {Kind}", ex.GetType().Name);
            return ex is GraphServiceException { StatusCode: HttpStatusCode.RequestEntityTooLarge }
                ? "This file is too large to download here. Open it in the browser."
                : "Could not download the file.";
        }
    }

    private void Cancel()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private void ResetContent()
    {
        Pages.Clear();
        Image = null;
        Text = null;
        Error = null;
        Subtitle = string.Empty;
        Kind = FilePreviewKind.Unsupported;
        FitToWindow = true;
        Zoom = 1;
        IsLoading = false;
        OnPropertyChanged(nameof(ExternalUrl));
        OnPropertyChanged(nameof(CanDownload));
    }

    private async Task LoadAsync(PreviewTarget target, CancellationToken ct)
    {
        try
        {
            var service = FilePreviewService.Current;
            if (service is null)
            {
                Fail("Not signed in.");
                return;
            }

            if (target.ImageUri is { } imageUri)
            {
                Kind = FilePreviewKind.Image;
                var cache = ImageCache.Current;
                var bmp = cache is null ? null : await cache.GetImageAsync(imageUri, target.ImageRequiresAuthentication, 2400);
                ct.ThrowIfCancellationRequested();
                if (bmp is null)
                {
                    Fail("The image could not be loaded.");
                    return;
                }

                Image = bmp;
                Subtitle = $"{bmp.PixelWidth} × {bmp.PixelHeight}";
                IsLoading = false;
                return;
            }

            if (target.WebUrl is null)
            {
                Fail("This attachment has no file link.");
                return;
            }

            var item = await service.ResolveAsync(target.WebUrl, ct);
            ct.ThrowIfCancellationRequested();
            if (item is null)
            {
                Fail("This file cannot be previewed here.");
                return;
            }

            _item = item;
            OnPropertyChanged(nameof(ExternalUrl));
            OnPropertyChanged(nameof(CanDownload));
            Title = item.Name;
            Subtitle = FilePreviewPolicy.FormatSize(item.Size);

            var kind = FilePreviewPolicy.Classify(item.Name, item.MimeType);
            if (kind == FilePreviewKind.Unsupported)
            {
                Fail("There is no preview for this file type.");
                return;
            }

            if (!FilePreviewPolicy.CanPreview(kind, item.Size))
            {
                Fail("This file is too large to preview.");
                return;
            }

            var bytes = await service.GetBytesAsync(item, kind, ct);
            ct.ThrowIfCancellationRequested();
            await ShowAsync(kind, bytes, ct);
        }
        catch (OperationCanceledException)
        {
            // closed or replaced by another preview
        }
        catch (GraphServiceException ex)
        {
            _logger.LogInformation("Preview failed: {Status}", (int)ex.StatusCode);
            Fail(ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                ? "You do not have access to preview this file here. Open it in the browser."
                : "The file could not be loaded.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or NotSupportedException or ArgumentException
            or TeamsFast.Core.Abstractions.AuthenticationRequiredException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            _logger.LogInformation("Preview failed: {Kind}", ex.GetType().Name);
            Fail("The file could not be shown.");
        }
    }

    private async Task ShowAsync(FilePreviewKind kind, byte[] bytes, CancellationToken ct)
    {
        switch (kind)
        {
            case FilePreviewKind.Image:
                Kind = kind;
                Image = await Task.Run(() => FilePreviewService.DecodeImage(bytes, 4096), ct);
                break;

            case FilePreviewKind.Text:
                Kind = kind;
                Text = await Task.Run(() => FilePreviewService.DecodeText(bytes), ct);
                break;

            default:
                await ShowPagesAsync(kind, bytes, ct);
                return;
        }

        IsLoading = false;
    }

    private async Task ShowPagesAsync(FilePreviewKind kind, byte[] bytes, CancellationToken ct)
    {
        var pdf = await PdfPreview.OpenAsync(bytes);
        ct.ThrowIfCancellationRequested();
        var count = Math.Min(pdf.PageCount, MaxListedPages);
        Task<System.Windows.Media.Imaging.BitmapSource> Render(int index) => pdf.RenderAsync(index, PagePixelWidth);
        var pages = new List<PreviewPageViewModel>(count);
        for (var i = 0; i < count; i++)
        {
            pages.Add(new PreviewPageViewModel(i + 1, await pdf.AspectRatioAsync(i), Render));
        }

        ct.ThrowIfCancellationRequested();
        foreach (var page in pages)
        {
            Pages.Add(page);
        }

        Kind = kind;
        var pageText = $"{pdf.PageCount} page{(pdf.PageCount == 1 ? string.Empty : "s")}";
        Subtitle = Subtitle.Length == 0 ? pageText : $"{Subtitle} · {pageText}";
        IsLoading = false;
    }

    private void Fail(string message)
    {
        Error = message;
        IsLoading = false;
    }
}
