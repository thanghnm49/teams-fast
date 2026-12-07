namespace TeamsFast.Core.Ui;

/// <summary>
/// How big an inline message image is shown. The placeholder uses the same rule as the finished picture (uniform fit into the
/// bubble's maximum), so a row keeps its height when its image is decoded, evicted from the cache and realized again.
/// </summary>
public static class InlineImageSizing
{
    public const double DefaultPlaceholderHeight = 160;

    /// <summary>Uniform fit of a <paramref name="pixelWidth"/> x <paramref name="pixelHeight"/> picture into <paramref name="maxWidth"/> x <paramref name="maxHeight"/> (never zero).</summary>
    public static (double Width, double Height) Fit(int pixelWidth, int pixelHeight, double maxWidth, double maxHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return (maxWidth, Math.Min(DefaultPlaceholderHeight, maxHeight));
        }

        var scale = Math.Min(maxWidth / pixelWidth, maxHeight / pixelHeight);
        return (Math.Max(1, Math.Round(pixelWidth * scale)), Math.Max(1, Math.Round(pixelHeight * scale)));
    }

    /// <summary>
    /// Placeholder size: the markup's own width and height win; otherwise the size remembered from an earlier decode; otherwise a default.
    /// </summary>
    public static (double Width, double Height) Placeholder(int? markupWidth, int? markupHeight, (int Width, int Height)? remembered, double maxWidth, double maxHeight)
    {
        if (markupWidth is > 0 && markupHeight is > 0)
        {
            var width = Math.Min(markupWidth.Value, maxWidth);
            return (width, Math.Min(markupHeight.Value * width / markupWidth.Value, maxHeight));
        }

        if (remembered is { } known && known.Width > 0 && known.Height > 0)
        {
            return Fit(known.Width, known.Height, maxWidth, maxHeight);
        }

        return (Math.Min(markupWidth ?? maxWidth, maxWidth), Math.Min(DefaultPlaceholderHeight, maxHeight));
    }
}
