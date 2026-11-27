using System.Text.RegularExpressions;

namespace TeamsFast.Core.Html;

/// <summary>An image sent inline as a Graph hosted content (base64 bytes + temporaryId, referenced by ../hostedContents/{n}/$value).</summary>
public sealed record OutgoingImage(byte[] Bytes, string ContentType);

/// <summary>An uploaded file sent as a <c>reference</c> attachment (contentUrl = the drive item's webUrl).</summary>
public sealed record OutgoingFileReference(string Id, string Name, string ContentUrl);

/// <summary>Validation rules for images and files the user attaches. Nothing is ever downloaded into the app.</summary>
public static partial class AttachmentPolicy
{
    /// <summary>Largest inline image (bytes before base64).</summary>
    public const int MaxImageBytes = 4 * 1024 * 1024;

    /// <summary>Most inline images per message.</summary>
    public const int MaxImagesPerMessage = 4;

    /// <summary>Most files per message.</summary>
    public const int MaxFilesPerMessage = 10;

    /// <summary>Largest file upload.</summary>
    public const long MaxFileBytes = 250L * 1024 * 1024;

    /// <summary>Files up to this size use a single PUT …/content; larger ones use an upload session.</summary>
    public const long SimpleUploadLimit = 4L * 1024 * 1024;

    /// <summary>Upload session chunk size: 10 × 320 KiB (Graph requires multiples of 320 KiB).</summary>
    public const int UploadChunkSize = 10 * 320 * 1024;

    /// <summary>OneDrive folder Teams uses for chat attachments.</summary>
    public const string ChatFilesFolder = "Microsoft Teams Chat Files";

    /// <summary>Detects PNG, JPEG, GIF or BMP from the leading bytes; null for anything else.</summary>
    public static string? SniffImageType(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 8 && head[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
        {
            return "image/png";
        }

        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (head.Length >= 6 && head[0] == (byte)'G' && head[1] == (byte)'I' && head[2] == (byte)'F' && head[3] == (byte)'8'
            && (head[4] == (byte)'7' || head[4] == (byte)'9') && head[5] == (byte)'a')
        {
            return "image/gif";
        }

        if (head.Length >= 2 && head[0] == (byte)'B' && head[1] == (byte)'M')
        {
            return "image/bmp";
        }

        return null;
    }

    /// <summary>
    /// Checks a local file chosen by the user (picker or drag): fully qualified local path, no device/UNC-namespace prefix, an existing
    /// regular file (not a directory or reparse point such as a symlink or junction), not empty and within <paramref name="maxBytes"/>.
    /// </summary>
    public static bool TryValidateLocalFile(string? path, long maxBytes, out FileInfo? file, out string error)
    {
        file = null;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)
            || path.Contains('\0', StringComparison.Ordinal))
        {
            error = "Only files on this PC can be attached.";
            return false;
        }

        FileInfo info;
        try
        {
            info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "The file doesn't exist.";
                return false;
            }

            if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            {
                error = "Folders, shortcuts and links can't be attached.";
                return false;
            }

            if (info.Length == 0)
            {
                error = "The file is empty.";
                return false;
            }

            if (info.Length > maxBytes)
            {
                error = $"The file is larger than {FormatSize(maxBytes)}.";
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            error = "The file can't be read.";
            return false;
        }

        file = info;
        error = string.Empty;
        return true;
    }

    /// <summary>Upload name: the sanitized file name (no path, reserved names or invalid characters); OneDrive also rejects a leading "~$".</summary>
    public static string UploadName(string? name)
    {
        var n = UrlPolicy.SanitizeFileName(name);
        n = n.Replace('#', '_').Replace('%', '_');
        return n.StartsWith("~$", StringComparison.Ordinal) ? "_" + n[1..] : n;
    }

    /// <summary>
    /// Attachment id for a reference attachment: the GUID inside the drive item's eTag (<c>"{GUID},n"</c>), as Teams does; a new GUID otherwise.
    /// </summary>
    public static string AttachmentIdFromETag(string? eTag)
    {
        var m = eTag is null ? null : EtagGuid().Match(eTag);
        return m is { Success: true } && Guid.TryParse(m.Value, out var g) ? g.ToString("D") : Guid.NewGuid().ToString("D");
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):0.#} GB",
        >= 1024L * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        >= 1024 => $"{bytes / 1024.0:0} KB",
        _ => $"{bytes} B",
    };

    [GeneratedRegex(@"[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}")]
    private static partial Regex EtagGuid();
}
