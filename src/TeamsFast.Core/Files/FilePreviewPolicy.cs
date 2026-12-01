using System.Globalization;
using System.Text;

namespace TeamsFast.Core.Files;

/// <summary>How the in-app preview shows a file.</summary>
public enum FilePreviewKind
{
    /// <summary>No preview: the user can open the file in the browser or download it.</summary>
    Unsupported = 0,
    Image = 1,
    Pdf = 2,
    /// <summary>Word / Excel / PowerPoint / RTF / OpenDocument: converted to PDF by Graph, then shown like a PDF.</summary>
    Office = 3,
    Text = 4,
}

/// <summary>A OneDrive / SharePoint file resolved from a sharing URL.</summary>
public sealed record DriveItemInfo(string DriveId, string ItemId, string Name, long Size, string? MimeType, string? WebUrl);

/// <summary>What the preview may fetch and show. Pure logic so it can be tested; nothing here touches the network or disk.</summary>
public static class FilePreviewPolicy
{
    public const long MaxImageBytes = 20L * 1024 * 1024;

    public const long MaxPdfBytes = 30L * 1024 * 1024;

    public const long MaxOfficeBytes = 30L * 1024 * 1024;

    public const long MaxTextBytes = 1024 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".tif", ".tiff", ".ico",
    };

    // Formats Graph can convert with ?format=pdf.
    private static readonly HashSet<string> OfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".dot", ".dotx", ".xls", ".xlsx", ".ppt", ".pptx", ".rtf", ".odt", ".ods", ".odp",
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".markdown", ".log", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".ini", ".cfg", ".conf", ".toml",
        ".cs", ".csx", ".js", ".ts", ".tsx", ".jsx", ".py", ".java", ".kt", ".go", ".rs", ".c", ".h", ".cpp", ".hpp", ".sql",
        ".sh", ".ps1", ".bat", ".cmd", ".html", ".htm", ".css", ".scss", ".xaml", ".csproj", ".sln", ".diff", ".patch",
    };

    /// <summary>Classifies by file extension first, then by mime type (SVG and unknown types are unsupported: SVG can carry script).</summary>
    public static FilePreviewKind Classify(string? name, string? mimeType)
    {
        var ext = Path.GetExtension(name ?? string.Empty);
        if (ext.Length > 0)
        {
            if (ImageExtensions.Contains(ext))
            {
                return FilePreviewKind.Image;
            }

            if (string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
            {
                return FilePreviewKind.Pdf;
            }

            if (OfficeExtensions.Contains(ext))
            {
                return FilePreviewKind.Office;
            }

            if (TextExtensions.Contains(ext))
            {
                return FilePreviewKind.Text;
            }
        }

        var mime = mimeType?.Split(';')[0].Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(mime))
        {
            return FilePreviewKind.Unsupported;
        }

        if (mime == "application/pdf")
        {
            return FilePreviewKind.Pdf;
        }

        if (mime.StartsWith("image/", StringComparison.Ordinal))
        {
            return mime.Contains("svg", StringComparison.Ordinal) ? FilePreviewKind.Unsupported : FilePreviewKind.Image;
        }

        return mime.StartsWith("text/", StringComparison.Ordinal) && !mime.Contains("html", StringComparison.Ordinal) || mime is "application/json" or "application/xml"
            ? FilePreviewKind.Text
            : FilePreviewKind.Unsupported;
    }

    public static long MaxBytes(FilePreviewKind kind) => kind switch
    {
        FilePreviewKind.Image => MaxImageBytes,
        FilePreviewKind.Pdf => MaxPdfBytes,
        FilePreviewKind.Office => MaxOfficeBytes,
        FilePreviewKind.Text => MaxTextBytes,
        _ => 0,
    };

    /// <summary>True when a file of <paramref name="size"/> bytes may be fetched for preview.</summary>
    public static bool CanPreview(FilePreviewKind kind, long size) =>
        kind != FilePreviewKind.Unsupported && size <= MaxBytes(kind);

    /// <summary>Whether the bytes come from Graph's PDF conversion (<c>content?format=pdf</c>) instead of the original.</summary>
    public static bool NeedsPdfConversion(FilePreviewKind kind) => kind == FilePreviewKind.Office;

    /// <summary>
    /// Encodes a sharing URL for <c>GET /shares/{id}/driveItem</c>: "u!" + base64url (no padding) of the URL. Null for anything that is not an absolute https URL.
    /// </summary>
    public static string? EncodeSharingUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return null;
        }

        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(uri.AbsoluteUri));
        return "u!" + b64.TrimEnd('=').Replace('/', '_').Replace('+', '-');
    }

    /// <summary>"1.4 MB" style size for the preview header and file cards.</summary>
    public static string FormatSize(long bytes)
    {
        if (bytes < 0)
        {
            return string.Empty;
        }

        string[] units = ["B", "KB", "MB", "GB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }

        return i == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes} B")
            : string.Create(CultureInfo.InvariantCulture, $"{v:0.#} {units[i]}");
    }
}
