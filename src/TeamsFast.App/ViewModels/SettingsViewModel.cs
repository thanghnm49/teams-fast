using CommunityToolkit.Mvvm.ComponentModel;
using TeamsFast.App.Services;

namespace TeamsFast.App.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly ThemeService _theme;

    public SettingsViewModel(SettingsStore store, ThemeService theme, ShellViewModel shell)
    {
        _store = store;
        _theme = theme;
        Shell = shell;
        var s = store.Current;
        Theme = s.Theme;
        FontSize = s.FontSize;
        Density = s.Density;
        NotificationsEnabled = s.NotificationsEnabled;
        NotificationPreview = s.NotificationPreview;
        CloseToTray = s.CloseToTray;
        ShowTaskbarBadge = s.ShowTaskbarBadge;
        LoadExternalImages = s.LoadExternalImages;
        HardwareAcceleration = s.HardwareAcceleration;
        SyncFoldersOneDrive = s.SyncFoldersOneDrive;
    }

    public ShellViewModel Shell { get; }

    public IReadOnlyList<ThemePreference> Themes { get; } = Enum.GetValues<ThemePreference>();

    public IReadOnlyList<Density> Densities { get; } = Enum.GetValues<Density>();

    public string DataLocation => AppPaths.LocalRoot;

    public string Version => typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    [ObservableProperty]
    public partial ThemePreference Theme { get; set; }

    [ObservableProperty]
    public partial double FontSize { get; set; }

    [ObservableProperty]
    public partial Density Density { get; set; }

    [ObservableProperty]
    public partial bool NotificationsEnabled { get; set; }

    [ObservableProperty]
    public partial bool NotificationPreview { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    [ObservableProperty]
    public partial bool ShowTaskbarBadge { get; set; }

    [ObservableProperty]
    public partial bool LoadExternalImages { get; set; }

    [ObservableProperty]
    public partial bool HardwareAcceleration { get; set; }

    [ObservableProperty]
    public partial bool SyncFoldersOneDrive { get; set; }

    partial void OnSyncFoldersOneDriveChanged(bool value)
    {
        if (!_previewOnly)
        {
            Save(s => s.SyncFoldersOneDrive = value);
        }

        _ = Shell.SetFolderSyncEnabledAsync(value);
    }

    private bool _previewOnly;

    /// <summary>Dev preview: shows the toggle on and starts sync for this run without saving the preference.</summary>
    internal void EnableFolderSyncForPreview()
    {
        _previewOnly = true;
        SyncFoldersOneDrive = true;
        _previewOnly = false;
    }

    partial void OnHardwareAccelerationChanged(bool value) => Save(s => s.HardwareAcceleration = value);

    partial void OnThemeChanged(ThemePreference value) => Save(s => s.Theme = value, applyTheme: true);

    partial void OnFontSizeChanged(double value) => Save(s => s.FontSize = Math.Round(value), applyTheme: true);

    partial void OnDensityChanged(Density value) => Save(s => s.Density = value, applyTheme: true);

    partial void OnNotificationsEnabledChanged(bool value) => Save(s => s.NotificationsEnabled = value);

    partial void OnNotificationPreviewChanged(bool value) => Save(s => s.NotificationPreview = value);

    partial void OnCloseToTrayChanged(bool value) => Save(s => s.CloseToTray = value);

    partial void OnShowTaskbarBadgeChanged(bool value) => Save(s => s.ShowTaskbarBadge = value);

    partial void OnLoadExternalImagesChanged(bool value)
    {
        Save(s => s.LoadExternalImages = value);
        if (ImageCache.Current is { } cache)
        {
            cache.AllowExternalImages = value;
        }
    }

    private void Save(Action<UserSettings> change, bool applyTheme = false)
    {
        change(_store.Current);
        _store.Save();
        if (applyTheme && System.Windows.Application.Current is not null)
        {
            _theme.Apply(_store.Current);
        }
    }
}
