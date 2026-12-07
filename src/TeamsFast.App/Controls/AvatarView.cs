using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TeamsFast.App.Services;

namespace TeamsFast.App.Controls;

/// <summary>Circular avatar: initials immediately, profile photo lazily (only when loaded into the visual tree), optional presence dot.</summary>
public sealed class AvatarView : Grid
{
    public static readonly DependencyProperty UserIdProperty = DependencyProperty.Register(
        nameof(UserId), typeof(string), typeof(AvatarView), new PropertyMetadata(null, (d, _) => ((AvatarView)d).Refresh()));

    public static readonly DependencyProperty DisplayNameProperty = DependencyProperty.Register(
        nameof(DisplayName), typeof(string), typeof(AvatarView), new PropertyMetadata(null, (d, _) => ((AvatarView)d).Refresh()));

    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(
        nameof(Size), typeof(double), typeof(AvatarView), new PropertyMetadata(32.0, (d, _) => ((AvatarView)d).Layout()));

    public static readonly DependencyProperty AvailabilityProperty = DependencyProperty.Register(
        nameof(Availability), typeof(string), typeof(AvatarView), new PropertyMetadata(null, (d, _) => ((AvatarView)d).UpdatePresence()));

    /// <summary>Shared frozen brushes: an avatar picks one by name hash instead of allocating a brush every time it is bound or recycled.</summary>
    private static readonly Brush[] Palette =
    [
        Frozen(0x5B, 0x6C, 0xF0), Frozen(0x0E, 0x9F, 0x6E), Frozen(0xD9, 0x7A, 0x06),
        Frozen(0xC0, 0x39, 0x6B), Frozen(0x2A, 0x8F, 0xC1), Frozen(0x8B, 0x5C, 0xF6),
        Frozen(0x4B, 0x8B, 0x3B), Frozen(0xB4, 0x54, 0x2F),
    ];

    private static readonly Brush PresenceAvailable = Frozen(0x2F, 0xBF, 0x71);
    private static readonly Brush PresenceBusy = Frozen(0xE5, 0x48, 0x4D);
    private static readonly Brush PresenceAway = Frozen(0xF5, 0xA5, 0x24);
    private static readonly Brush PresenceOffline = Frozen(0x80, 0x84, 0x8E);

    private readonly Ellipse _background = new();
    private readonly TextBlock _initials = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold };
    private readonly Ellipse _photo = new() { Visibility = Visibility.Collapsed };
    private readonly Ellipse _presence = new() { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed, StrokeThickness = 2 };
    private int _version;

    public AvatarView()
    {
        Children.Add(_background);
        Children.Add(_initials);
        Children.Add(_photo);
        Children.Add(_presence);
        _presence.SetResourceReference(Shape.StrokeProperty, "SidebarBackground");
        Loaded += (_, _) => LoadPhoto();
        Layout();
    }

    public string? UserId
    {
        get => (string?)GetValue(UserIdProperty);
        set => SetValue(UserIdProperty, value);
    }

    public string? DisplayName
    {
        get => (string?)GetValue(DisplayNameProperty);
        set => SetValue(DisplayNameProperty, value);
    }

    public double Size
    {
        get => (double)GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public string? Availability
    {
        get => (string?)GetValue(AvailabilityProperty);
        set => SetValue(AvailabilityProperty, value);
    }

    public static Brush? PresenceBrush(string? availability) => availability switch
    {
        "Available" or "AvailableIdle" => PresenceAvailable,
        "Busy" or "BusyIdle" or "DoNotDisturb" => PresenceBusy,
        "Away" or "BeRightBack" => PresenceAway,
        "Offline" => PresenceOffline,
        _ => null,
    };

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static string Initials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "?";
        }

        var parts = name.Split([' ', '.', '_', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        var letters = parts.Where(p => char.IsLetterOrDigit(p[0])).Take(2).Select(p => char.ToUpperInvariant(p[0]));
        var s = new string([.. letters]);
        return s.Length == 0 ? name[..1] : s;
    }

    private void Layout()
    {
        var s = Size;
        Width = s;
        Height = s;
        _initials.FontSize = Math.Max(9, s * 0.38);
        var dot = Math.Max(8, s * 0.32);
        _presence.Width = dot;
        _presence.Height = dot;
        _presence.Margin = new Thickness(0, 0, -2, -2);
    }

    private void Refresh()
    {
        _version++;
        var key = UserId ?? DisplayName ?? string.Empty;
        var hash = 0;
        foreach (var ch in key)
        {
            hash = unchecked((hash * 31) + ch);
        }

        _background.Fill = Palette[Math.Abs(hash % Palette.Length)];
        _initials.Text = Initials(DisplayName);
        _photo.Visibility = Visibility.Collapsed;
        _photo.Fill = null;
        if (IsLoaded)
        {
            LoadPhoto();
        }
    }

    private async void LoadPhoto()
    {
        var userId = UserId;
        var cache = ImageCache.Current;
        if (string.IsNullOrEmpty(userId) || cache is null)
        {
            return;
        }

        var version = _version;
        var px = (int)Math.Ceiling(Size * VisualTreeHelper.GetDpi(this).DpiScaleX);
        var bmp = await cache.GetAvatarAsync(userId, Math.Max(48, px));
        if (bmp is not null && version == _version)
        {
            _photo.Fill = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
            _photo.Visibility = Visibility.Visible;
        }
    }

    private void UpdatePresence()
    {
        var brush = PresenceBrush(Availability);
        _presence.Fill = brush;
        _presence.Visibility = brush is null ? Visibility.Collapsed : Visibility.Visible;
    }
}
