namespace TeamsFast.Core.Models;

/// <summary>Text for unread-count badges (rail, taskbar overlay).</summary>
public static class UnreadBadge
{
    public const int MaxShown = 99;

    /// <summary>Null for zero or less, the number up to 99, then "99+".</summary>
    public static string? Text(int count) =>
        count <= 0 ? null : count > MaxShown ? MaxShown.ToString(System.Globalization.CultureInfo.InvariantCulture) + "+" : count.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
