using System.Text.Json;
using System.Text.Json.Serialization;

namespace TeamsFast.App.Services;

public enum ThemePreference
{
    System,
    Light,
    Dark,
}

public enum Density
{
    Compact,
    Comfortable,
}

/// <summary>Non-sensitive per-user preferences (no tokens, no message content).</summary>
public sealed class UserSettings
{
    public ThemePreference Theme { get; set; } = ThemePreference.System;
    public double FontSize { get; set; } = 14;
    public Density Density { get; set; } = Density.Compact;
    public bool NotificationsEnabled { get; set; } = true;
    public bool NotificationPreview { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool ShowTaskbarBadge { get; set; } = true;
    /// <summary>Off by default: loading images from non-Microsoft hosts reveals the client IP to those hosts.</summary>
    public bool LoadExternalImages { get; set; }
    /// <summary>
    /// Off by default: WPF's Direct3D path loads the GPU driver stack (on Intel iGPUs ~170 MB of DLLs plus driver heaps),
    /// roughly doubling private memory for no visible gain in a text UI. Takes effect on restart.
    /// </summary>
    public bool HardwareAcceleration { get; set; }
    /// <summary>
    /// Off by default: when on, the chat folder layout (folder names, order, collapsed state and which chat ids are in which
    /// folder) is stored as folders.json in the user's OneDrive app folder so other PCs can merge it.
    /// </summary>
    public bool SyncFoldersOneDrive { get; set; }
    public double SidebarWidth { get; set; } = 340;
    public bool SidebarCollapsed { get; set; }
    public string? LastHomeAccountId { get; set; }
    public double WindowWidth { get; set; } = 1200;
    public double WindowHeight { get; set; } = 780;
    public bool WindowMaximized { get; set; }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(UserSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext
{
}

public sealed class SettingsStore
{
    private readonly string _path;

    public SettingsStore(string path)
    {
        _path = path;
        Current = Load();
    }

    public UserSettings Current { get; }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(Current, SettingsJsonContext.Default.UserSettings));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private UserSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var s = JsonSerializer.Deserialize(File.ReadAllBytes(_path), SettingsJsonContext.Default.UserSettings);
                if (s is not null)
                {
                    s.FontSize = Math.Clamp(s.FontSize, 11, 20);
                    s.SidebarWidth = Math.Clamp(s.SidebarWidth, 200, 520);
                    return s;
                }
            }
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }

        return new UserSettings();
    }
}
