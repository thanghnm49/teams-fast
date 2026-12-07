using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using TeamsFast.App.Services;
using TeamsFast.App.ViewModels;
using TeamsFast.App.Views;
using TeamsFast.Auth;
using TeamsFast.Core.Configuration;
using TeamsFast.Platform;

namespace TeamsFast.App;

public partial class App : Application
{
    private const string InstanceMutexName = @"Local\TeamsFast.Desktop.SingleInstance";
    private const string ActivateEventName = @"Local\TeamsFast.Desktop.Activate";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWait;
    private ILoggerFactory? _loggers;
    private ILogger? _logger;
    private ShellViewModel? _shell;
    private MainWindow? _window;
    private TrayIcon? _tray;
    private AuthService? _auth;
    private bool _exiting;

    /// <summary>
    /// Software rendering unless the user enabled hardware acceleration. Must run before the first window is created.
    /// TEAMSFAST_RENDER=hardware|software overrides the setting (used by benchmarks).
    /// </summary>
    private static void ApplyRenderMode(UserSettings settings)
    {
        var overrideMode = Environment.GetEnvironmentVariable("TEAMSFAST_RENDER");
        var hardware = overrideMode?.Trim().ToUpperInvariant() switch
        {
            "HARDWARE" => true,
            "SOFTWARE" => false,
            _ => settings.HardwareAcceleration,
        };
        if (!hardware)
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var instanceSuffix = string.Empty;
#if DEBUG
        if (e.Args.Contains(DevPreview.Flag, StringComparer.OrdinalIgnoreCase))
        {
            instanceSuffix = ".DevPreview"; // the synthetic preview may run beside a real signed-in instance
        }
#endif
        _instanceMutex = new Mutex(true, InstanceMutexName + instanceSuffix, out var isFirst);
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName + instanceSuffix);
        if (!isFirst)
        {
            _activateEvent.Set();
            Shutdown();
            return;
        }

        _loggers = LoggerFactory.Create(b => b
            .SetMinimumLevel(LogLevel.Information)
            .AddProvider(new FileLoggerProvider(AppPaths.Logs, LogLevel.Information)));
        _logger = _loggers.CreateLogger<App>();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _logger.LogError(args.Exception, "Unobserved task exception");
            args.SetObserved();
        };

        var settings = new SettingsStore(AppPaths.SettingsFile);
        ApplyRenderMode(settings.Current);
        var theme = new ThemeService();
#if DEBUG
        if (e.Args.FirstOrDefault(arg => arg.StartsWith(DevPreview.ThemeFlag + "=", StringComparison.OrdinalIgnoreCase)) is { } forced
            && Enum.TryParse<ThemePreference>(forced[(DevPreview.ThemeFlag.Length + 1)..], ignoreCase: true, out var forcedTheme))
        {
            theme.ForcedPreference = forcedTheme;
        }
#endif
        theme.Apply(settings.Current);

        AppConfig? config = null;
        string? configError = null;
        try
        {
            var env = Environment.GetEnvironmentVariables()
                .Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(d => (string)d.Key, d => d.Value as string, StringComparer.OrdinalIgnoreCase);
            string? embedded = null;
            using (var res = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("TeamsFast.embedded.env"))
            {
                if (res is not null)
                {
                    using var reader = new StreamReader(res);
                    embedded = reader.ReadToEnd();
                }
            }

            var envFiles = AppPaths.EnvFiles.ToList();
            config = AppConfigLoader.Load(envFiles, env, embedded);
            _logger.LogInformation("Configuration sources: embedded={Embedded}, files={Files}", embedded is not null, envFiles.Count(File.Exists));
        }
        catch (ConfigurationException ex)
        {
            configError = ex.Message;
            _logger.LogWarning("Configuration invalid: {Message}", ex.Message);
        }

        var toasts = new ToastNotifier("TeamsFast", AppPaths.IconPng, _loggers.CreateLogger<ToastNotifier>());
        _ = Task.Run(toasts.Initialize);
        if (config is not null)
        {
            _auth = new AuthService(config, AppPaths.TokenCache, () => _window?.Handle ?? IntPtr.Zero, _loggers.CreateLogger<AuthService>());
        }

        _shell = new ShellViewModel(config, configError, _auth, settings, theme, toasts, _loggers);
        _window = new MainWindow(_shell, settings);
        _window.SourceInitialized += (_, _) => theme.ApplyTitleBar(_window);
        _window.Closed += (_, _) => ExitApplication();
        _window.ContentRendered += (_, _) =>
        {
            var ms = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
            _logger.LogInformation("perf startup.first_render_ms={Ms:F0}", ms);
        };
        _window.Show();

        SetupTray();
        _activateWait = ThreadPool.RegisterWaitForSingleObject(_activateEvent, (_, _) =>
            Dispatcher.BeginInvoke(() => _window?.ShowFromTray()), null, Timeout.Infinite, executeOnlyOnce: false);

        var sw = Stopwatch.StartNew();
#if DEBUG
        if (e.Args.Contains(DevPreview.Flag, StringComparer.OrdinalIgnoreCase))
        {
            _window.Title = "TeamsFast — DEVELOPMENT PREVIEW (synthetic sample data, not connected to Microsoft Teams)";
            if (e.Args.FirstOrDefault(arg => arg.StartsWith(DevPreview.ScreenFlag + "=", StringComparison.OrdinalIgnoreCase)) is { } screen)
            {
                // Signed-out screens for captures: no preview session, no sign-in attempt.
                _shell.ConfigurationError = screen.EndsWith("=signin", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : "AZURE_CLIENT_ID is not set (development preview sample).";
                return;
            }

            DevPreview.IncomingIntervalSeconds = DevPreview.ParseIncoming(e.Args);
            DevPreview.Heavy = e.Args.Contains(DevPreview.HeavyFlag, StringComparer.OrdinalIgnoreCase);
            await _shell.StartDevPreviewAsync(e.Args.Contains(DevPreview.TeamFlag, StringComparer.OrdinalIgnoreCase));
            _logger.LogInformation("perf startup.session_ready_ms={Ms} (dev preview)", sw.ElapsedMilliseconds);
            if (e.Args.FirstOrDefault(arg => arg.StartsWith(DevPreview.SearchFlag + "=", StringComparison.OrdinalIgnoreCase)) is { } search)
            {
                _window.ShowSearch();
                await _shell.RunDevPreviewSearchAsync(search[(DevPreview.SearchFlag.Length + 1)..], e.Args.FirstOrDefault(arg => arg.StartsWith(DevPreview.SearchOpenFlag + "=", StringComparison.OrdinalIgnoreCase))?[(DevPreview.SearchOpenFlag.Length + 1)..]);
            }

            if (e.Args.FirstOrDefault(arg => arg.StartsWith(DevPreview.PeopleFlag + "=", StringComparison.OrdinalIgnoreCase)) is { } people)
            {
                await _shell.RunDevPreviewPeopleAsync(people[(DevPreview.PeopleFlag.Length + 1)..], e.Args.Contains(DevPreview.PeopleFlag + "-open", StringComparer.OrdinalIgnoreCase));
            }

            if (e.Args.Contains(DevPreview.AttachFlag, StringComparer.OrdinalIgnoreCase) || e.Args.Contains(DevPreview.AttachFlag + "-send", StringComparer.OrdinalIgnoreCase))
            {
                await _shell.RunDevPreviewAttachmentsAsync(e.Args.Contains(DevPreview.AttachFlag + "-send", StringComparer.OrdinalIgnoreCase));
            }

            if (e.Args.Contains(DevPreview.CalendarFlag, StringComparer.OrdinalIgnoreCase))
            {
                _shell.ShowCalendarCommand.Execute(null);
            }

            if (e.Args.Contains(DevPreview.FolderSyncFlag, StringComparer.OrdinalIgnoreCase))
            {
                await _shell.RunDevPreviewFolderSyncAsync();
            }

            if (e.Args.Contains(DevPreview.SettingsFlag, StringComparer.OrdinalIgnoreCase))
            {
                _shell.ToggleSettingsCommand.Execute(null);
            }

            if (e.Args.FirstOrDefault(arg => arg.StartsWith(DevPreview.SettingsFlag + "=", StringComparison.OrdinalIgnoreCase)) is { } card)
            {
                _shell.ToggleSettingsCommand.Execute(null);
                _window.ShowSettingsCard(card[(DevPreview.SettingsFlag.Length + 1)..]);
            }

            if (e.Args.FirstOrDefault(arg => arg.StartsWith(DevPreview.TabFlag + "=", StringComparison.OrdinalIgnoreCase)) is { } tabArg
                && _shell.FolderTabs.FirstOrDefault(t => string.Equals(t.Title, tabArg[(DevPreview.TabFlag.Length + 1)..], StringComparison.OrdinalIgnoreCase)) is { } wantedTab)
            {
                _shell.SelectTabCommand.Execute(wantedTab);
            }

            if (e.Args.FirstOrDefault(arg => arg.StartsWith(DevPreview.PopupFlag + "=", StringComparison.OrdinalIgnoreCase)) is { } popup)
            {
                _window.OpenDevPopup(popup[(DevPreview.PopupFlag.Length + 1)..]);
            }

            if (e.Args.FirstOrDefault(arg => arg.StartsWith("--bench-chats=", StringComparison.OrdinalIgnoreCase)) is { } benchChats
                && int.TryParse(benchChats["--bench-chats=".Length..], System.Globalization.CultureInfo.InvariantCulture, out var chatCount))
            {
                _logger.LogInformation("perf {Result}", await _window.RunChatSwitchBenchmarkAsync(chatCount));
                if (!e.Args.Contains("--bench-keep", StringComparer.OrdinalIgnoreCase))
                {
                    ExitApplication();
                }
            }

            if (e.Args.FirstOrDefault(arg => arg.StartsWith("--bench-threads=", StringComparison.OrdinalIgnoreCase)) is { } benchThreads
                && int.TryParse(benchThreads["--bench-threads=".Length..], System.Globalization.CultureInfo.InvariantCulture, out var threadCount))
            {
                _logger.LogInformation("perf {Result}", await _window.RunThreadSwitchBenchmarkAsync(threadCount));
                ExitApplication();
            }

            if (e.Args.Contains("--bench-scroll-hover", StringComparer.OrdinalIgnoreCase))
            {
                _logger.LogInformation("perf {Result}", await _window.RunHoverScrollBenchmarkAsync());
                ExitApplication();
            }

            if (e.Args.Contains("--bench-scroll", StringComparer.OrdinalIgnoreCase))
            {
                _logger.LogInformation("perf {Result}", await _window.RunScrollBenchmarkAsync());
                ExitApplication();
            }

            return;
        }
#endif
        await _shell.InitializeAsync();
        _logger.LogInformation("perf startup.session_ready_ms={Ms} (since window shown)", sw.ElapsedMilliseconds);
    }

    private void SetupTray()
    {
        try
        {
            _tray = new TrayIcon(AppPaths.IconIco, "TeamsFast");
            _tray.LeftClick += (_, _) => Dispatcher.BeginInvoke(() => _window?.ShowFromTray());
            _tray.RightClick += (_, _) => Dispatcher.BeginInvoke(ShowTrayMenu);
            if (_shell is { } shell)
            {
                shell.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(ShellViewModel.UnreadCount))
                    {
                        _tray?.SetTooltip(shell.UnreadCount > 0 ? "TeamsFast — " + shell.UnreadCount + " unread" : "TeamsFast");
                    }
                };
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger?.LogWarning("Tray icon unavailable: {Kind}", ex.GetType().Name);
        }
    }

    private void ShowTrayMenu()
    {
        _tray?.ActivateForMenu();
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Open TeamsFast" };
        open.Click += (_, _) => _window?.ShowFromTray();
        var exit = new MenuItem { Header = "Exit" };
        exit.Click += (_, _) => ExitApplication();
        menu.Items.Add(open);
        menu.Items.Add(new Separator());
        menu.Items.Add(exit);
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private async void ExitApplication()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        if (_window is not null)
        {
            _window.AllowClose = true;
            if (_window.IsLoaded)
            {
                _window.Close();
            }
        }

        try
        {
            if (_shell is not null)
            {
                await _shell.DisposeAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _logger?.LogWarning("Error during shutdown: {Kind}", ex.GetType().Name);
        }

        _tray?.Dispose();
        _auth?.Dispose();
        ImageCache.Current?.Dispose();
        _activateWait?.Unregister(null);
        _loggers?.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _activateEvent?.Dispose();
        if (_instanceMutex is not null)
        {
            try
            {
                _instanceMutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }

            _instanceMutex.Dispose();
        }

        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unhandled UI exception");
        MessageBox.Show(
            "An unexpected error occurred. Details were written to the log file in " + AppPaths.Logs,
            "TeamsFast", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
