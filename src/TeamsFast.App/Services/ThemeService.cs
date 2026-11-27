using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace TeamsFast.App.Services;

/// <summary>
/// Applies the app's own color dictionary, font size and density. Fluent <c>ThemeMode</c> is deliberately not used: it injects
/// its dictionary at merged index 0, which this service swaps, and its templates are heavier than the app's own implicit
/// styles in Themes/Controls.xaml.
/// </summary>
public sealed partial class ThemeService
{
    private static readonly Uri DarkColors = new("Themes/Colors.Dark.xaml", UriKind.Relative);
    private static readonly Uri LightColors = new("Themes/Colors.Light.xaml", UriKind.Relative);
    private ThemePreference _preference = ThemePreference.System;

    public ThemeService()
    {
        Current = this;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
    }

    /// <summary>The app's theme service (one per process), for secondary windows that need the title-bar theme.</summary>
    public static ThemeService? Current { get; private set; }

    public bool IsDark { get; private set; } = true;

    /// <summary>Development captures only (<c>--dev-theme=light|dark</c>): overrides the saved theme without changing settings.</summary>
    public ThemePreference? ForcedPreference { get; set; }

    public void Apply(UserSettings settings)
    {
        _preference = ForcedPreference ?? settings.Theme;
        ApplyTheme();
        var res = Application.Current.Resources;
        var size = Math.Clamp(settings.FontSize, 11, 20);
        res["UiFontSize"] = size;
        res["UiFontSizeSmall"] = size - 2;
        res["UiFontSizeLarge"] = size + 2;
        var compact = settings.Density == Density.Compact;
        res["MessagePadding"] = compact ? new Thickness(16, 1, 16, 1) : new Thickness(18, 3, 18, 3);
        res["MessageHeaderPadding"] = compact ? new Thickness(16, 8, 16, 1) : new Thickness(18, 14, 18, 3);
        res["ChatItemPadding"] = compact ? new Thickness(8, 5, 8, 5) : new Thickness(10, 8, 10, 8);
        res["ChatAvatarSize"] = compact ? 30.0 : 36.0;
    }

    private void ApplyTheme()
    {
        var dark = _preference switch
        {
            ThemePreference.Dark => true,
            ThemePreference.Light => false,
            _ => SystemPrefersDark(),
        };
        IsDark = dark;
        var app = Application.Current;
        foreach (Window w in app.Windows)
        {
            ApplyTitleBar(w);
        }

        var dicts = app.Resources.MergedDictionaries;
        var colors = new ResourceDictionary { Source = dark ? DarkColors : LightColors };
        if (dicts.Count > 0)
        {
            dicts[0] = colors;
        }
        else
        {
            dicts.Insert(0, colors);
        }
    }

    /// <summary>Matches the native title bar to the theme (DWMWA_USE_IMMERSIVE_DARK_MODE, Windows 10 20H1+).</summary>
    public void ApplyTitleBar(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        var value = IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, 20, ref value, sizeof(int));
    }

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && _preference == ThemePreference.System)
        {
            Application.Current?.Dispatcher.BeginInvoke(ApplyTheme);
        }
    }

    private static bool SystemPrefersDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch (System.Security.SecurityException)
        {
            return true;
        }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
