using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TeamsFast.Core.Models;

namespace TeamsFast.App.Services;

/// <summary>Draws the red unread-count circle that is shown over the taskbar icon.</summary>
public static class TaskbarBadge
{
    private static readonly Dictionary<string, BitmapSource> Cache = [];

    /// <summary>Null when there is nothing unread. Bitmaps are cached per text.</summary>
    public static BitmapSource? Render(int count)
    {
        var text = UnreadBadge.Text(count);
        if (text is null)
        {
            return null;
        }

        if (Cache.TryGetValue(text, out var cached))
        {
            return cached;
        }

        const int size = 32;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)), new Pen(Brushes.White, 2), new Point(size / 2.0, size / 2.0), size / 2.0 - 1, size / 2.0 - 1);
            var fontSize = text.Length switch { 1 => 20.0, 2 => 17.0, _ => 13.0 };
            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal), fontSize, Brushes.White, 1.0);
            dc.DrawText(ft, new Point((size - ft.Width) / 2, (size - ft.Height) / 2));
        }

        var bmp = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        bmp.Freeze();
        Cache[text] = bmp;
        return bmp;
    }

    public static string Description(int count) => count == 1 ? "1 unread chat" : count.ToString(CultureInfo.CurrentCulture) + " unread chats";
}
