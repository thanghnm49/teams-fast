using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using TeamsFast.Core.Html;

namespace TeamsFast.App.ViewModels;

/// <summary>A pending attachment shown as a chip in the composer: an inline image (hosted content) or a file to upload.</summary>
public sealed partial class ComposerAttachmentViewModel : ObservableObject
{
    private ComposerAttachmentViewModel(string name, long length)
    {
        Name = name;
        Length = length;
    }

    public string Name { get; }

    public long Length { get; }

    public string SizeText => AttachmentPolicy.FormatSize(Length);

    public bool IsImage => Image is not null;

    /// <summary>Inline image bytes (validated by decoding), or null for a file.</summary>
    public OutgoingImage? Image { get; private init; }

    /// <summary>Small decoded preview for the chip (images only).</summary>
    public ImageSource? Thumbnail { get; private init; }

    /// <summary>Local file to upload (files only). Re-validated right before upload.</summary>
    public string? FilePath { get; private init; }

    /// <summary>Set after a successful upload so a failed send doesn't upload again.</summary>
    public OutgoingFileReference? Uploaded { get; set; }

    [ObservableProperty]
    public partial double Progress { get; set; }

    [ObservableProperty]
    public partial bool IsUploading { get; set; }

    public string AccessibleText => (IsImage ? "Image " : "File ") + Name + ", " + SizeText;

    public static ComposerAttachmentViewModel ForImage(string name, OutgoingImage image, ImageSource thumbnail) =>
        new(name, image.Bytes.Length) { Image = image, Thumbnail = thumbnail };

    public static ComposerAttachmentViewModel ForFile(FileInfo file) =>
        new(AttachmentPolicy.UploadName(file.Name), file.Length) { FilePath = file.FullName };
}

/// <summary>Turns pasted bitmaps and image files into validated inline images (decoded once to prove they are images).</summary>
public static class ImageAttachmentLoader
{
    private const int ThumbnailHeight = 56;

    /// <summary>Validates raw image bytes (signature + full decode) and builds a thumbnail. Returns null with a reason when rejected.</summary>
    public static (OutgoingImage? Image, ImageSource? Thumbnail, string? Error) FromBytes(byte[] bytes)
    {
        if (bytes.Length > AttachmentPolicy.MaxImageBytes)
        {
            return (null, null, $"Images can be at most {AttachmentPolicy.FormatSize(AttachmentPolicy.MaxImageBytes)}.");
        }

        var type = AttachmentPolicy.SniffImageType(bytes);
        if (type is null)
        {
            return (null, null, "That file isn't a supported image (PNG, JPEG, GIF or BMP).");
        }

        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0 || (long)frame.PixelWidth * frame.PixelHeight > 100_000_000)
            {
                return (null, null, "The image dimensions aren't supported.");
            }

            if (type == "image/bmp")
            {
                // Teams doesn't render BMP hosted contents reliably; send it as PNG.
                return FromBitmap(frame);
            }

            return (new OutgoingImage(bytes, type), Thumbnail(frame), null);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException or OverflowException or System.Runtime.InteropServices.COMException)
        {
            return (null, null, "The image couldn't be read.");
        }
    }

    /// <summary>Encodes a pasted bitmap as PNG (or JPEG when the PNG is over the size cap).</summary>
    public static (OutgoingImage? Image, ImageSource? Thumbnail, string? Error) FromBitmap(BitmapSource bitmap)
    {
        var png = Encode(new PngBitmapEncoder(), bitmap);
        if (png.Length <= AttachmentPolicy.MaxImageBytes)
        {
            return (new OutgoingImage(png, "image/png"), Thumbnail(bitmap), null);
        }

        var jpeg = Encode(new JpegBitmapEncoder { QualityLevel = 85 }, bitmap);
        return jpeg.Length <= AttachmentPolicy.MaxImageBytes
            ? (new OutgoingImage(jpeg, "image/jpeg"), Thumbnail(bitmap), null)
            : (null, null, $"The image is larger than {AttachmentPolicy.FormatSize(AttachmentPolicy.MaxImageBytes)} even when compressed.");
    }

    private static byte[] Encode(BitmapEncoder encoder, BitmapSource bitmap)
    {
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static ImageSource Thumbnail(BitmapSource source)
    {
        var scale = Math.Min(1.0, ThumbnailHeight / (double)Math.Max(1, source.PixelHeight));
        var thumb = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        var frozen = new WriteableBitmap(thumb);
        frozen.Freeze();
        return frozen;
    }
}
