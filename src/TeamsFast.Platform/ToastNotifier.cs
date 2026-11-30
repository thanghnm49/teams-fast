using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Windows.UI.Notifications;

namespace TeamsFast.Platform;

/// <summary>
/// Native Windows toast notifications for an unpackaged desktop app.
/// Registers an AppUserModelID under HKCU\Software\Classes\AppUserModelId (no admin rights needed).
/// Activation is handled in-process while the app runs.
/// </summary>
public enum ToastStatus
{
    Unknown = 0,
    Enabled = 1,
    DisabledInWindows = 2,
    DisabledByPolicy = 3,
}

public sealed partial class ToastNotifier
{
    public const string AppUserModelId = "TeamsFast.Desktop";
    private readonly ILogger _logger;
    private readonly string _displayName;
    private readonly string? _iconPngPath;
    private ToastNotifierWrapper? _notifier;
    private bool _initialized;
    private readonly object _initLock = new();

    /// <remarks>Construction is cheap; the WinRT notification stack is loaded on first use to keep idle memory low.</remarks>
    public ToastNotifier(string displayName, string? iconPngPath, ILogger<ToastNotifier> logger)
    {
        _logger = logger;
        _displayName = displayName;
        _iconPngPath = iconPngPath;
        _ = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
    }

    private void EnsureInitialized()
    {
        lock (_initLock)
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            InitializeCore();
        }
    }

    private void InitializeCore()
    {
        var displayName = _displayName;
        var iconPngPath = _iconPngPath;
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppUserModelId}"))
            {
                key.SetValue("DisplayName", displayName);
                if (iconPngPath is not null && File.Exists(iconPngPath))
                {
                    key.SetValue("IconUri", iconPngPath);
                }
            }

            if (Environment.ProcessPath is { } exe)
            {
                var ok = StartMenuShortcut.EnsureExists(displayName, exe, AppUserModelId);
                _logger.LogInformation("Start-menu shortcut for toasts: {Ok}", ok);
            }

            _notifier = CreateNotifier();
            Status = _notifier.Notifier.Setting switch
            {
                NotificationSetting.Enabled => ToastStatus.Enabled,
                NotificationSetting.DisabledForApplication or NotificationSetting.DisabledForUser => ToastStatus.DisabledInWindows,
                NotificationSetting.DisabledByGroupPolicy => ToastStatus.DisabledByPolicy,
                _ => ToastStatus.Unknown,
            };
            _logger.LogInformation("Toast setting: {Status}", Status);
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or SecurityException or IOException)
        {
            _logger.LogWarning("Toast notifications unavailable: {Kind}", ex.GetType().Name);
        }
    }

    /// <summary>What Windows reports for this app's notifications (valid after <see cref="Initialize"/> or the first <see cref="Show"/>).</summary>
    public ToastStatus Status { get; private set; } = ToastStatus.Unknown;

    /// <summary>Loads the notification stack now (registers the shortcut) so the first real toast isn't delayed.</summary>
    public void Initialize() => EnsureInitialized();

    /// <summary>Raised on the toast's thread with the activation argument (e.g. a chat id).</summary>
    public event EventHandler<string>? Activated;

    public void Show(string title, string body, string argument, string? tag)
    {
        EnsureInitialized();
        if (_notifier is null)
        {
            return;
        }

        try
        {
            var xml = new Windows.Data.Xml.Dom.XmlDocument();
            xml.LoadXml(
                "<toast launch=\"" + EscapeXml(argument) + "\"><visual><binding template=\"ToastGeneric\">" +
                "<text hint-maxLines=\"1\">" + EscapeXml(Truncate(title, 120)) + "</text>" +
                "<text>" + EscapeXml(Truncate(body, 300)) + "</text>" +
                "</binding></visual><audio src=\"ms-winsoundevent:Notification.IM\"/></toast>");
            var toast = new ToastNotification(xml)
            {
                Group = "chats",
                ExpirationTime = DateTimeOffset.Now.AddHours(12),
            };
            if (tag is not null)
            {
                toast.Tag = tag.Length > 64 ? tag[..64] : tag;
            }

            toast.Activated += (_, e) =>
            {
                var arg = (e as ToastActivatedEventArgs)?.Arguments ?? argument;
                Activated?.Invoke(this, arg);
            };
            _notifier.Notifier.Show(toast);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException)
        {
            _logger.LogWarning("Failed to show toast: {Kind}", ex.GetType().Name);
        }
    }

    public static void ClearHistory()
    {
        try
        {
            ToastNotificationManager.History.Clear(AppUserModelId);
        }
        catch (COMException)
        {
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static ToastNotifierWrapper CreateNotifier() =>
        new(ToastNotificationManager.CreateToastNotifier(AppUserModelId));

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static string EscapeXml(string s) => SecurityElement.Escape(s) ?? string.Empty;

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SetCurrentProcessExplicitAppUserModelID(string appId);

    private sealed record ToastNotifierWrapper(Windows.UI.Notifications.ToastNotifier Notifier);
}
