using TeamsFast.Core.Files;

namespace TeamsFast.Tests;

public sealed class FilePreviewPolicyTests
{
    [Theory]
    [InlineData("photo.PNG", null, FilePreviewKind.Image)]
    [InlineData("scan.jpeg", "application/octet-stream", FilePreviewKind.Image)]
    [InlineData("spec.pdf", null, FilePreviewKind.Pdf)]
    [InlineData("report.docx", null, FilePreviewKind.Office)]
    [InlineData("budget.xlsx", null, FilePreviewKind.Office)]
    [InlineData("deck.pptx", null, FilePreviewKind.Office)]
    [InlineData("notes.txt", null, FilePreviewKind.Text)]
    [InlineData("Program.cs", null, FilePreviewKind.Text)]
    [InlineData("data.json", null, FilePreviewKind.Text)]
    [InlineData("archive.zip", "application/zip", FilePreviewKind.Unsupported)]
    [InlineData("noext", null, FilePreviewKind.Unsupported)]
    [InlineData(null, null, FilePreviewKind.Unsupported)]
    public void Classify_uses_the_extension(string? name, string? mime, FilePreviewKind expected) =>
        Assert.Equal(expected, FilePreviewPolicy.Classify(name, mime));

    [Theory]
    [InlineData("blob", "application/pdf", FilePreviewKind.Pdf)]
    [InlineData("blob", "image/webp", FilePreviewKind.Image)]
    [InlineData("blob", "text/plain; charset=utf-8", FilePreviewKind.Text)]
    [InlineData("blob", "image/svg+xml", FilePreviewKind.Unsupported)] // SVG can carry script
    [InlineData("page", "text/html", FilePreviewKind.Unsupported)]
    [InlineData("blob", "application/x-msdownload", FilePreviewKind.Unsupported)]
    public void Classify_falls_back_to_the_mime_type(string name, string mime, FilePreviewKind expected) =>
        Assert.Equal(expected, FilePreviewPolicy.Classify(name, mime));

    [Fact]
    public void SVG_is_never_previewed_because_it_can_carry_script()
    {
        Assert.Equal(FilePreviewKind.Unsupported, FilePreviewPolicy.Classify("logo.svg", null));
        Assert.Equal(FilePreviewKind.Unsupported, FilePreviewPolicy.Classify("logo.svg", "image/svg+xml"));
    }

    [Fact]
    public void Size_caps_apply_per_kind()
    {
        Assert.True(FilePreviewPolicy.CanPreview(FilePreviewKind.Image, FilePreviewPolicy.MaxImageBytes));
        Assert.False(FilePreviewPolicy.CanPreview(FilePreviewKind.Image, FilePreviewPolicy.MaxImageBytes + 1));
        Assert.False(FilePreviewPolicy.CanPreview(FilePreviewKind.Pdf, FilePreviewPolicy.MaxPdfBytes + 1));
        Assert.False(FilePreviewPolicy.CanPreview(FilePreviewKind.Office, FilePreviewPolicy.MaxOfficeBytes + 1));
        Assert.True(FilePreviewPolicy.CanPreview(FilePreviewKind.Text, FilePreviewPolicy.MaxTextBytes));
        Assert.False(FilePreviewPolicy.CanPreview(FilePreviewKind.Text, FilePreviewPolicy.MaxTextBytes + 1));
        Assert.False(FilePreviewPolicy.CanPreview(FilePreviewKind.Unsupported, 1));
    }

    [Fact]
    public void Only_Office_files_are_converted_to_PDF()
    {
        Assert.True(FilePreviewPolicy.NeedsPdfConversion(FilePreviewKind.Office));
        Assert.False(FilePreviewPolicy.NeedsPdfConversion(FilePreviewKind.Pdf));
        Assert.False(FilePreviewPolicy.NeedsPdfConversion(FilePreviewKind.Image));
    }

    [Fact]
    public void Sharing_urls_are_encoded_as_u_bang_base64url_without_padding()
    {
        // Example from the Graph docs: https://onedrive.live.com/redir?resid=1231244193912!12&authKey=1201919!12&e=2125123
        const string url = "https://example.com/a?x=1&y=~/z";
        var id = FilePreviewPolicy.EncodeSharingUrl(url);
        Assert.NotNull(id);
        Assert.StartsWith("u!", id, StringComparison.Ordinal);
        Assert.DoesNotContain('=', id);
        Assert.DoesNotContain('+', id);
        Assert.DoesNotContain('/', id);
        var b64 = id[2..].Replace('-', '+').Replace('_', '/');
        b64 = b64.PadRight(b64.Length + ((4 - b64.Length % 4) % 4), '=');
        Assert.Equal(new Uri(url).AbsoluteUri, System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("http://example.com/file.docx")]
    [InlineData("file:///C:/secret.txt")]
    [InlineData("https://user:pass@example.com/file.docx")]
    public void Only_plain_https_urls_can_be_resolved(string? url) =>
        Assert.Null(FilePreviewPolicy.EncodeSharingUrl(url));

    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(5L * 1024 * 1024, "5 MB")]
    [InlineData(-1, "")]
    public void FormatSize_is_compact(long bytes, string expected) =>
        Assert.Equal(expected, FilePreviewPolicy.FormatSize(bytes));
}
