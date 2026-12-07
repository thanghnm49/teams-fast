using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using TeamsFast.App.Services;
using TeamsFast.Auth;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Configuration;
using TeamsFast.Core.Models;
using TeamsFast.Core.Ui;
using TeamsFast.Graph;
using TeamsFast.Platform;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.App.ViewModels;

public sealed record AccountChoice(string HomeAccountId, string Username, bool IsCurrent);

public sealed record PresenceChoice(string Availability, string Activity, string Label);

/// <summary>Top-level application state: authentication, session lifecycle, sidebar, active conversation, settings.</summary>
public sealed partial class ShellViewModel : ObservableObject, IAsyncDisposable, ISearchNavigator
{
    private readonly AppConfig? _config;
    private readonly AuthService? _auth;
    private readonly SettingsStore _settings;
    private readonly ThemeService _theme;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger _logger;
    private readonly ToastNotifier? _toasts;
    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, ChatListItemViewModel> _chatItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastChannelByTeam = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<ChannelInfo>> _channelNameCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PersonResultViewModel> _personItems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FolderHeaderViewModel> _headerItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FolderTabViewModel> _tabItems = new(StringComparer.Ordinal);
    private bool _suppressTabRebuild;
    private IReadOnlyList<UserProfile> _peopleResults = [];
    private string _peopleQuery = string.Empty;
    private CancellationTokenSource? _peopleCts;
    private AppSession? _session;
    private CancellationTokenSource? _activitySweep;
    private bool _suppressNavigation;
    private string? _pendingClaims;
    private CancellationTokenSource? _interactiveCts;
    private bool _isForeground = true;
    private bool _isWindowVisible = true;

    public ShellViewModel(AppConfig? config, string? configError, AuthService? auth, SettingsStore settings, ThemeService theme, ToastNotifier? toasts, ILoggerFactory loggers)
    {
        _config = config;
        _auth = auth;
        _settings = settings;
        _theme = theme;
        _toasts = toasts;
        _loggers = loggers;
        _logger = loggers.CreateLogger<ShellViewModel>();
        _dispatcher = Dispatcher.CurrentDispatcher;
        ConfigurationError = configError;
        Settings = new SettingsViewModel(settings, theme, this);
        Preview = new FilePreviewViewModel(loggers.CreateLogger<FilePreviewViewModel>());
        if (_toasts is not null)
        {
            _toasts.Activated += (_, chatId) => _dispatcher.BeginInvoke(() => ActivateFromNotification(chatId));
        }
    }

    /// <summary>Raised when the window should be shown/brought to front (tray, toast).</summary>
    public event EventHandler? ShowWindowRequested;

    public SettingsViewModel Settings { get; }

    /// <summary>The in-app file / image preview overlay.</summary>
    public FilePreviewViewModel Preview { get; }

    /// <summary>Sidebar rows in chat view: chats matching the filter, then "People in your organization" while filtering.</summary>
    public ObservableCollection<SidebarItemViewModel> SidebarItems { get; } = [];

    public ObservableCollection<AccountChoice> Accounts { get; } = [];

    public IReadOnlyList<PresenceChoice> PresenceChoices { get; } =
        PreferredPresence.Options.Select(o => new PresenceChoice(o.Availability, o.Activity, o.Label)).ToList();

    public AppSession? Session => _session;

    public string? MyUserId => _session?.Sync.Me.UserId;

    [ObservableProperty]
    public partial string? ConfigurationError { get; set; }

    [ObservableProperty]
    public partial bool IsSignedIn { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool CanCancelBusy { get; set; }

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    [ObservableProperty]
    public partial string? SignInError { get; set; }

    [ObservableProperty]
    public partial bool NeedsReauthentication { get; set; }

    [ObservableProperty]
    public partial ConnectionState Connection { get; set; } = ConnectionState.Connecting;

    [ObservableProperty]
    public partial string ConnectionText { get; set; } = "Connecting…";

    [ObservableProperty]
    public partial string? MyName { get; set; }

    [ObservableProperty]
    public partial string? MyEmail { get; set; }

    [ObservableProperty]
    public partial string? MyAvailability { get; set; }

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial ChatListItemViewModel? SelectedChat { get; set; }

    /// <summary>The highlighted sidebar row. Chats open on selection; people open on click or Enter (<see cref="OpenPersonCommand"/>).</summary>
    [ObservableProperty]
    public partial SidebarItemViewModel? SelectedSidebarItem { get; set; }

    /// <summary>True while a directory search for the sidebar filter is in flight.</summary>
    [ObservableProperty]
    public partial bool IsSearchingPeople { get; set; }

    /// <summary>Why directory results are missing (consent, connection), shown under the chat list while filtering.</summary>
    [ObservableProperty]
    public partial string? PeopleNotice { get; set; }

    [ObservableProperty]
    public partial MessageStreamViewModel? Conversation { get; set; }

    public ObservableCollection<TeamItemViewModel> Teams { get; } = [];

    public ObservableCollection<ChannelItemViewModel> Channels { get; } = [];

    [ObservableProperty]
    public partial TeamItemViewModel? SelectedTeam { get; set; }

    [ObservableProperty]
    public partial ChannelItemViewModel? SelectedChannel { get; set; }

    /// <summary>True while a team is selected in the rail (sidebar shows channels instead of chats).</summary>
    [ObservableProperty]
    public partial bool IsTeamView { get; set; }

    /// <summary>Why teams are unavailable (missing scopes/consent), shown in place of the team list.</summary>
    [ObservableProperty]
    public partial string? TeamsNotice { get; set; }

    public bool IsChatView => !IsTeamView;

    /// <summary>The Chats rail item is highlighted in chat view unless the calendar is open.</summary>
    public bool IsChatRailSelected => IsChatView && !IsCalendarOpen;

    [ObservableProperty]
    public partial bool IsSettingsOpen { get; set; }

    [ObservableProperty]
    public partial bool IsSidebarCollapsed { get; set; }

    /// <summary>Message search for the current session (null while signed out).</summary>
    [ObservableProperty]
    public partial SearchViewModel? Search { get; private set; }

    [ObservableProperty]
    public partial bool IsSearchOpen { get; set; }

    /// <summary>Calendar agenda for the current session (null while signed out).</summary>
    [ObservableProperty]
    public partial CalendarViewModel? Calendar { get; private set; }

    [ObservableProperty]
    public partial bool IsCalendarOpen { get; set; }

    private bool CalendarEnabled => IsDevPreview || (_config?.HasCalendarAccess ?? false);

    private readonly HashSet<string> _remindedEvents = new(StringComparer.Ordinal);
    private DispatcherTimer? _reminderTimer;

    partial void OnIsCalendarOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsChatRailSelected));
        UpdateTabHighlight();
        if (value)
        {
            IsSettingsOpen = false;
            IsSearchOpen = false;
            Calendar?.RefreshCommand.Execute(null);
        }
    }

    [RelayCommand]
    private void ShowCalendar()
    {
        if (Calendar is not null)
        {
            IsCalendarOpen = true;
        }
    }

    private void StartCalendar(AppSession session)
    {
        if (!CalendarEnabled)
        {
            Calendar = new CalendarViewModel(null,
                "The calendar is off. Add " + AppConfig.CalendarScope + " to GRAPH_SCOPES, grant consent in the app registration, then restart.");
            return;
        }

        var calendar = new CalendarViewModel(session.Calendar, null);
        Calendar = calendar;
        session.Calendar.Updated += (_, events) => _dispatcher.BeginInvoke(() =>
        {
            if (_session == session)
            {
                calendar.Apply(events);
                CheckReminders();
            }
        });
        session.Calendar.StatusChanged += (_, status) => _dispatcher.BeginInvoke(() => { if (_session == session) { calendar.ApplyStatus(status); } });
        session.Calendar.Start();
        _reminderTimer = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => CheckReminders(), _dispatcher);
        _reminderTimer.Start();
    }

    private void StopCalendar()
    {
        _reminderTimer?.Stop();
        _reminderTimer = null;
        IsCalendarOpen = false;
        Calendar = null;
        _remindedEvents.Clear();
    }

    /// <summary>"Starting in 5 min" toasts: once per event (and start time), only when notifications are on.</summary>
    private void CheckReminders()
    {
        if (_session is not { } session)
        {
            return;
        }

        var due = CalendarAgenda.DueReminders(session.Calendar.Events, DateTimeOffset.Now, _remindedEvents);
        foreach (var e in due)
        {
            _remindedEvents.Add(CalendarAgenda.ReminderKey(e));
            if (!_settings.Current.NotificationsEnabled || _toasts is null)
            {
                continue;
            }

            var minutes = Math.Max(1, (int)Math.Ceiling((e.Start - DateTimeOffset.Now).TotalMinutes));
            var title = _settings.Current.NotificationPreview ? e.Subject : "Upcoming meeting";
            var body = $"Starts in {minutes} min ({e.Start.ToLocalTime():t})"
                + (_settings.Current.NotificationPreview && e.Location is { } loc ? " · " + loc : string.Empty)
                + (e.JoinUrl is not null ? " · Teams meeting" : string.Empty);
            _toasts.Show(title, body, CalendarToastPrefix + e.Id, "cal-" + e.Id);
        }
    }

    private const string CalendarToastPrefix = "calendar|";

    [ObservableProperty]
    public partial int UnreadCount { get; set; }

    public bool ShowSignIn => !IsSignedIn && ConfigurationError is null;

    partial void OnIsSignedInChanged(bool value) => OnPropertyChanged(nameof(ShowSignIn));

    partial void OnConfigurationErrorChanged(string? value) => OnPropertyChanged(nameof(ShowSignIn));

    /// <summary>Typing in the filter box rebuilds the sidebar once the typing pauses; clearing it is immediate.</summary>
    private static readonly TimeSpan FilterDebounce = TimeSpan.FromMilliseconds(80);

    private CancellationTokenSource? _filterCts;

    partial void OnFilterTextChanged(string value)
    {
        _filterCts?.Cancel();
        _filterCts?.Dispose();
        _filterCts = null;
        if (string.IsNullOrEmpty(value))
        {
            RebuildSidebar();
        }
        else
        {
            _ = RebuildSidebarAfterPauseAsync();
        }

        _ = SearchPeopleDebouncedAsync(value);
    }

    private async Task RebuildSidebarAfterPauseAsync()
    {
        var cts = new CancellationTokenSource();
        _filterCts = cts;
        try
        {
            await Task.Delay(FilterDebounce, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (ReferenceEquals(_filterCts, cts))
        {
            RebuildSidebar();
        }
    }

    partial void OnSelectedChatChanged(ChatListItemViewModel? value)
    {
        if (value is not null)
        {
            IsCalendarOpen = false;
        }

        if (value is not null || SelectedSidebarItem is ChatListItemViewModel)
        {
            SelectedSidebarItem = value;
        }

        _ = OpenChatAsync(value);
        RememberLastChat(value);
    }

    partial void OnSelectedSidebarItemChanged(SidebarItemViewModel? value)
    {
        // A row leaving the list (filtering) clears the list selection but keeps the open conversation.
        if (value is ChatListItemViewModel chat)
        {
            SelectedChat = chat;
        }
    }

    partial void OnSelectedTeamChanged(TeamItemViewModel? value)
    {
        if (value is not null)
        {
            IsCalendarOpen = false;
        }

        _ = OpenTeamAsync(value);
    }

    partial void OnSelectedChannelChanged(ChannelItemViewModel? oldValue, ChannelItemViewModel? newValue) => _ = OpenChannelAsync(oldValue, newValue);

    partial void OnIsTeamViewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsChatView));
        OnPropertyChanged(nameof(IsChatRailSelected));
        UpdateTabHighlight();
    }

    partial void OnIsSidebarCollapsedChanged(bool value)
    {
        _settings.Current.SidebarCollapsed = value;
        _settings.Save();
    }

    // ---------------- Startup / auth ----------------

    public async Task InitializeAsync()
    {
        IsSidebarCollapsed = _settings.Current.SidebarCollapsed;
        if (_auth is null || ConfigurationError is not null)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Restoring session…";
        try
        {
            await _auth.InitializeAsync();
            var account = await _auth.TryRestoreAsync(_settings.Current.LastHomeAccountId, CancellationToken.None);
            if (account is not null)
            {
                await StartSessionAsync(account);
            }
        }
        catch (Exception ex) when (ex is MsalException or HttpRequestException or IOException or InvalidOperationException)
        {
            _logger.LogWarning("Session restore failed: {Kind}", ex.GetType().Name);
            SignInError = "Couldn't restore your session. Please sign in.";
        }
        finally
        {
            IsBusy = false;
            StatusMessage = null;
        }
    }

    [RelayCommand]
    private void CancelBusy() => _interactiveCts?.Cancel();

    [RelayCommand]
    private async Task SignIn() => await InteractiveSignInAsync(selectAccount: true);

    [RelayCommand]
    private async Task Reauthenticate()
    {
        if (_auth is null)
        {
            return;
        }

        try
        {
            IsBusy = true;
            await _auth.SignInInteractiveAsync(_pendingClaims, selectAccount: false, CancellationToken.None);
            _pendingClaims = null;
            NeedsReauthentication = false;
            _session?.Sync.ResumeAfterAuthentication();
            _session?.FolderSync?.SyncNow();
        }
        catch (MsalException ex)
        {
            StatusMessage = ex is MsalClientException { ErrorCode: "authentication_canceled" } ? null : "Sign-in failed: " + ex.ErrorCode;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task AddAccount() => await InteractiveSignInAsync(selectAccount: true);

    [RelayCommand]
    private async Task SwitchAccount(AccountChoice? choice)
    {
        if (_auth is null || choice is null || choice.IsCurrent)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var account = await _auth.SwitchAccountAsync(choice.HomeAccountId, CancellationToken.None)
                ?? await _auth.SignInInteractiveAsync(null, selectAccount: false, CancellationToken.None);
            await StartSessionAsync(account);
        }
        catch (MsalException ex)
        {
            StatusMessage = "Couldn't switch account: " + ex.ErrorCode;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SignOut() => await SignOutCoreAsync(clearData: false);

    [RelayCommand]
    private async Task SignOutAndClearData()
    {
        var confirm = MessageBox.Show(
            "Sign out and permanently delete this account's local cache (messages, chat list, keys) from this PC?\nMessages remain in Microsoft Teams.",
            "Sign out and clear data", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.OK)
        {
            await SignOutCoreAsync(clearData: true);
        }
    }

    [RelayCommand]
    private async Task ClearCache()
    {
        if (_session is null || _auth?.CurrentAccount is not { } account)
        {
            return;
        }

        var confirm = MessageBox.Show(
            "Delete the local message cache for this account? It will be downloaded again from Microsoft Graph.",
            "Clear local cache", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
        {
            return;
        }

        await StopSessionAsync();
        CacheDatabase.DeleteAccountData(AppPaths.AccountDirectory(account.AccountKey));
        ImageCache.Current?.Clear();
        FilePreviewService.Current?.Clear();
        Preview.CloseCommand.Execute(null);
        await StartSessionAsync(account);
    }

    private async Task InteractiveSignInAsync(bool selectAccount)
    {
        if (_auth is null)
        {
            return;
        }

        IsBusy = true;
        SignInError = null;
        StatusMessage = "Complete sign-in in your browser…";
        _interactiveCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        CanCancelBusy = true;
        try
        {
            await _auth.InitializeAsync();
            var account = await _auth.SignInInteractiveAsync(null, selectAccount, _interactiveCts.Token);
            CanCancelBusy = false;
            await StartSessionAsync(account);
        }
        catch (OperationCanceledException)
        {
            SignInError = "Sign-in was cancelled.";
        }
        catch (MsalClientException ex) when (ex.ErrorCode == "authentication_canceled")
        {
            SignInError = "Sign-in was cancelled.";
        }
        catch (MsalException ex)
        {
            _logger.LogWarning("Interactive sign-in failed: {Code}", ex.ErrorCode);
            SignInError = $"Sign-in failed ({ex.ErrorCode}). Check that the app registration has the redirect URI {_config?.RedirectUri} under 'Mobile and desktop applications' and that the requested permissions are granted.";
        }
        finally
        {
            CanCancelBusy = false;
            _interactiveCts?.Dispose();
            _interactiveCts = null;
            IsBusy = false;
            StatusMessage = null;
        }
    }

    private async Task SignOutCoreAsync(bool clearData)
    {
        if (_auth is null)
        {
            return;
        }

        var account = _auth.CurrentAccount;
        await StopSessionAsync();
        await _auth.SignOutAsync(account?.HomeAccountId);
        if (clearData && account is not null)
        {
            CacheDatabase.DeleteAccountData(AppPaths.AccountDirectory(account.AccountKey));
            ToastNotifier.ClearHistory();
        }

        ImageCache.Current?.Clear();
        FilePreviewService.Current?.Clear();
        Preview.CloseCommand.Execute(null);
        _settings.Current.LastHomeAccountId = null;
        _settings.Save();
        IsSignedIn = false;
        IsSettingsOpen = false;
        await RefreshAccountsAsync();
    }

#if DEBUG
    /// <summary>Dev preview: one favorite, an expanded "Projects" folder with the group chats and a collapsed "Customers" folder.</summary>
    private async Task SeedDevPreviewFoldersAsync()
    {
        if (_session is not { } session || session.Sync.Folders.Count > 1)
        {
            return;
        }

        var chats = session.Sync.SortedChats();
        var projects = await session.Sync.CreateFolderAsync("Projects");
        var customers = await session.Sync.CreateFolderAsync("Customers");
        var oneOnOne = chats.Where(c => c.Kind == ChatKind.OneOnOne).ToList();
        foreach (var c in chats.Where(c => c.Kind == ChatKind.Group).Take(4))
        {
            await session.Sync.MoveChatToFolderAsync(c.Id, projects.Id);
        }

        foreach (var c in oneOnOne.Skip(3).Take(3))
        {
            await session.Sync.MoveChatToFolderAsync(c.Id, customers.Id);
        }

        if (oneOnOne.Skip(1).FirstOrDefault() is { } favorite)
        {
            await session.Sync.SetFavoriteAsync(favorite.Id, true);
        }

        await session.Sync.SetFolderCollapsedAsync(customers.Id, true);

        // A rule-driven folder: the other "Project … – sync" group chats and every meeting chat land here on their own.
        var syncs = await session.Sync.CreateFolderAsync("Sync calls");
        await session.Sync.SetFolderRulesAsync(syncs.Id, FolderRuleSet.Create(
        [
            new FolderRule { Kind = ChatKind.Group, TitleContains = "SYNC" },
            new FolderRule { Kind = ChatKind.Meeting },
        ]));
        RebuildSidebar();
    }

    /// <summary>Debug-only development preview with synthetic data (see DevPreview). Never used in Release builds.</summary>
    public async Task StartDevPreviewAsync(bool openTeam = false)
    {
        IsDevPreview = true;
        var account = DevPreview.Account.Info;
        await StartSessionAsync(account, () => AppSession.CreateAsync(account, new DevPreview.Tokens(), offlineCache: false, _loggers, new DevPreview.Handler()));
        for (var i = 0; i < 50 && SidebarItems.Count == 0; i++)
        {
            await Task.Delay(100);
        }

        await SeedDevPreviewFoldersAsync();
        SelectedChat = SidebarItems.OfType<ChatListItemViewModel>().FirstOrDefault();
        if (!openTeam)
        {
            return;
        }

        for (var i = 0; i < 50 && Teams.Count == 0; i++)
        {
            await Task.Delay(100);
        }

        SelectedTeam = Teams.FirstOrDefault();
        for (var i = 0; i < 50 && Conversation is not ChannelViewModel { Messages.Count: > 0 }; i++)
        {
            await Task.Delay(100);
        }

        if (Conversation is ChannelViewModel channel && channel.Messages.LastOrDefault(m => m.HasReplies) is { } post)
        {
            channel.OpenThread(post);
        }

        // Two channels with new activity: the sidebar dots and the team's rail badge. The first sweep pass must be over.
        await Task.Delay(2500);
        foreach (var other in Channels.Where(c => c != SelectedChannel).Take(2))
        {
            other.HasNewActivity = true;
        }

        if (SelectedTeam is { } team)
        {
            UpdateTeamActivity(team);
        }
    }

    /// <summary>Debug-only: adds a generated image and a 6 MB sample file to the open chat's composer; optionally sends them.</summary>
    public async Task RunDevPreviewAttachmentsAsync(bool send)
    {
        for (var i = 0; i < 50 && Conversation is null; i++)
        {
            await Task.Delay(100);
        }

        if (Conversation is not { } conv)
        {
            return;
        }

        var (image, thumb, _) = ImageAttachmentLoader.FromBitmap(DevPreview.SampleImage());
        if (image is not null)
        {
            conv.AddImage("Screenshot 2026-11-27.png", image, thumb!);
        }

        conv.ErrorText = conv.AddFile(DevPreview.SampleFile());
        if (send)
        {
            conv.ComposerText = "Ảnh chụp và báo cáo đây nhé";
            await conv.SendCommand.ExecuteAsync(null);
        }
    }

    /// <summary>Debug-only: types a sidebar filter (chats + directory people); optionally opens the first person.</summary>
    public async Task RunDevPreviewPeopleAsync(string filter, bool openFirstPerson)
    {
        FilterText = filter;
        for (var i = 0; i < 50 && !SidebarItems.OfType<PersonResultViewModel>().Any(); i++)
        {
            await Task.Delay(100);
        }

        if (openFirstPerson && SidebarItems.OfType<PersonResultViewModel>().FirstOrDefault() is { } person)
        {
            SelectedSidebarItem = person;
            await OpenPersonCommand.ExecuteAsync(person);
        }
    }

    /// <summary>Debug-only: runs a message search in the preview (UI captures); optionally opens the first "channel" reply or "chat" hit.</summary>
    public async Task RunDevPreviewSearchAsync(string query, string? open)
    {
        for (var i = 0; i < 50 && Teams.Count == 0; i++)
        {
            await Task.Delay(100);
        }

        if (Search is not { } search)
        {
            return;
        }

        IsSearchOpen = true;
        search.Query = query;
        await search.SearchCommand.ExecuteAsync(null);
        var hit = open switch
        {
            "channel" => search.Results.FirstOrDefault(r => r.IsChannel && r.Hit.ReplyToId is not null),
            "chat" => search.Results.FirstOrDefault(r => !r.IsChannel),
            _ => null,
        };
        if (hit is not null)
        {
            await search.OpenCommand.ExecuteAsync(hit);
        }
    }
#endif

    /// <summary>True only in the Debug development preview; the UI shows a "sample data" banner.</summary>
    [ObservableProperty]
    public partial bool IsDevPreview { get; private set; }

    private bool TeamsEnabled => IsDevPreview || (_config?.HasTeamsAccess ?? false);

    private async Task StartSessionAsync(AccountInfo account, Func<Task<AppSession>>? factory = null)
    {
        await StopSessionAsync();
        IsBusy = true;
        StatusMessage = "Loading…";
        try
        {
            var session = factory is not null ? await factory() : await AppSession.CreateAsync(account, _auth!, _config!, _loggers);
            _session = session;
            ImageCache.Current ??= new ImageCache(() => _session?.Graph, _loggers.CreateLogger<ImageCache>());
            FilePreviewService.Current ??= new FilePreviewService(() => _session?.Graph, _loggers.CreateLogger<FilePreviewService>());
            ImageCache.Current.AllowExternalImages = Settings.LoadExternalImages;

            session.Sync.IncludeHidden = ShowHiddenChats;
            session.Sync.ChatsUpdated += (_, chats) => _dispatcher.BeginInvoke(() => { if (_session == session) { ApplyChats(chats); } });
            session.Sync.FoldersUpdated += (_, _) => _dispatcher.BeginInvoke(() => { if (_session == session) { RebuildSidebar(); } });
            session.Sync.MessagesUpdated += (_, u) => ApplyOnUiThread(session, u);
            session.Sync.ConnectionChanged += (_, s) => _dispatcher.BeginInvoke(() => { if (_session == session) { SetConnection(s); } });
            session.Sync.IncomingActivity += (_, a) => _dispatcher.BeginInvoke(() => { if (_session == session) { Notify(a); } });
            session.Sync.AuthenticationRequired += (_, claims) => _dispatcher.BeginInvoke(() =>
            {
                if (_session == session)
                {
                    _pendingClaims = claims;
                    NeedsReauthentication = true;
                }
            });
            session.Presence.PresenceUpdated += (_, list) => _dispatcher.BeginInvoke(() => { if (_session == session) { ApplyPresence(list); } });
            session.Channels.MessagesUpdated += (_, u) => ApplyOnUiThread(session, u);
            session.Channels.Activity += (_, a) => _dispatcher.BeginInvoke(() => { if (_session == session) { NotifyChannel(a); } });
            session.Channels.ChannelUnavailable += (_, message) => _dispatcher.BeginInvoke(() =>
            {
                if (_session == session && Conversation is ChannelViewModel cv)
                {
                    cv.ErrorText = message;
                }
            });

            StartCalendar(session);
            var search = new SearchViewModel(session.Graph, this, _logger);
            search.Opened += (_, _) => IsSearchOpen = false;
            Search = search;

            MyName = session.Profile?.DisplayName ?? account.Username;
            MyEmail = session.Profile?.Mail ?? account.Username;
            IsSignedIn = true;
            SignInError = null;
            if (!IsDevPreview)
            {
                _settings.Current.LastHomeAccountId = account.HomeAccountId;
                _settings.Save();
            }

            var chats = await session.Sync.StartAsync();
            ApplyChats(chats);
            StartFolderSyncIfEnabled(session);
            if (!IsDevPreview)
            {
                await RestoreActiveTabAsync(session);
                await RestoreLastChatAsync(session);
            }

            session.Sync.IsForeground = _isForeground;
            session.Sync.IsWindowVisible = _isWindowVisible;
            session.Presence.IsForeground = _isForeground;
            session.Presence.Start();
            session.Channels.IsForeground = _isForeground;
            _ = RefreshProfileAsync(session);
            StartPresenceSession(session);
            _ = LoadTeamsAsync(session);
            await RefreshAccountsAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException)
        {
            _logger.LogError(ex, "Failed to open local cache");
            StatusMessage = "Couldn't open the local cache: " + ex.GetType().Name;
        }
        finally
        {
            IsBusy = false;
            if (StatusMessage == "Loading…")
            {
                StatusMessage = null;
            }
        }
    }

    private async Task StopSessionAsync()
    {
        _suppressNavigation = true;
        Preview.CloseCommand.Execute(null);
        FilePreviewService.Current?.Clear();
        try
        {
            StopActivitySweep();
            Conversation = null;
            SelectedChannel = null;
            SelectedTeam = null;
            IsTeamView = false;
            SelectedChat = null;
        }
        finally
        {
            _suppressNavigation = false;
        }

        IsSearchOpen = false;
        StopCalendar();
        Search?.Cancel();
        Search = null;
        _channelNameCache.Clear();
        Channels.Clear();
        Teams.Clear();
        TeamsNotice = null;
        _lastChannelByTeam.Clear();
        CancelPeopleSearch();
        SidebarItems.Clear();
        _chatItems.Clear();
        _headerItems.Clear();
        StopPresenceSession();
        if (_session is { } s)
        {
            _session = null;
            await ClearPresenceSessionAsync(s);
            await s.DisposeAsync();
        }
    }

    private async Task RefreshProfileAsync(AppSession session)
    {
        try
        {
            var me = await session.RefreshProfileAsync(CancellationToken.None);
            if (_session == session)
            {
                MyName = me.DisplayName;
                MyEmail = me.Mail ?? me.UserPrincipalName;
                var presence = await session.Graph.GetMyPresenceAsync(CancellationToken.None);
                MyAvailability = presence.Availability;
            }
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            _logger.LogInformation("Profile refresh failed: {Kind}", ex.GetType().Name);
        }
    }

    private async Task RefreshAccountsAsync()
    {
        Accounts.Clear();
        if (_auth is null)
        {
            return;
        }

        try
        {
            foreach (var a in await _auth.GetCachedAccountsAsync())
            {
                Accounts.Add(new AccountChoice(a.HomeAccountId, a.Username, a.HomeAccountId == _auth.CurrentAccount?.HomeAccountId));
            }
        }
        catch (MsalException)
        {
        }
    }

    // ---------------- Presence ----------------

    private static readonly TimeSpan PresenceSessionLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan PresenceHold = TimeSpan.FromSeconds(15);
    private DispatcherTimer? _presenceKeepAlive;
    private DateTimeOffset _myPresenceHoldUntil;
    private bool _presenceSessionDenied;

    /// <summary>
    /// Presence only follows the preferred status while the user has a presence session, so TeamsFast registers its own
    /// (setPresence, one hour) and renews it every 30 minutes while signed in.
    /// </summary>
    private void StartPresenceSession(AppSession session)
    {
        StopPresenceSession();
        _presenceSessionDenied = false;
        _ = RefreshPresenceSessionAsync(session);
        _presenceKeepAlive = new DispatcherTimer(TimeSpan.FromMinutes(30), DispatcherPriority.Background, (_, _) =>
        {
            if (_session == session)
            {
                _ = RefreshPresenceSessionAsync(session);
            }
        }, _dispatcher);
        _presenceKeepAlive.Start();
    }

    private void StopPresenceSession()
    {
        _presenceKeepAlive?.Stop();
        _presenceKeepAlive = null;
    }

    private string PresenceSessionId => _config?.ClientId ?? "TeamsFast";

    private async Task RefreshPresenceSessionAsync(AppSession session)
    {
        if (_presenceSessionDenied)
        {
            return;
        }

        try
        {
            await session.Graph.SetSessionPresenceAsync(session.Sync.Me.UserId, PresenceSessionId, "Available", "Available", PresenceSessionLifetime, CancellationToken.None);
        }
        catch (GraphServiceException ex) when (ex.IsForbidden)
        {
            _presenceSessionDenied = true;
            StopPresenceSession();
            StatusMessage = "Status changes need the Presence.ReadWrite permission, which isn't granted.";
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            _logger.LogInformation("Presence session refresh failed: {Kind}", ex.GetType().Name);
        }
    }

    private async Task ClearPresenceSessionAsync(AppSession session)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await session.Graph.ClearSessionPresenceAsync(session.Sync.Me.UserId, PresenceSessionId, cts.Token);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or OperationCanceledException)
        {
            _logger.LogInformation("Presence session clear failed: {Kind}", ex.GetType().Name);
        }
    }

    [RelayCommand]
    private async Task SetPresence(PresenceChoice? choice)
    {
        if (_session is not { } session)
        {
            return;
        }

        try
        {
            if (choice is null)
            {
                await session.Graph.ClearPreferredPresenceAsync(session.Sync.Me.UserId, CancellationToken.None);
            }
            else
            {
                // The session must exist or Graph keeps reporting Offline whatever the preferred status is.
                await RefreshPresenceSessionAsync(session);
                await session.Graph.SetPreferredPresenceAsync(session.Sync.Me.UserId, choice.Availability, choice.Activity, null, CancellationToken.None);
                MyAvailability = choice.Availability;
                _myPresenceHoldUntil = DateTimeOffset.UtcNow + PresenceHold;
            }

            await Task.Delay(1500);
            if (_session == session)
            {
                var p = await session.Graph.GetMyPresenceAsync(CancellationToken.None);
                if (choice is null || p.Availability == choice.Availability)
                {
                    _myPresenceHoldUntil = default;
                    MyAvailability = p.Availability;
                }
            }
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException)
        {
            _myPresenceHoldUntil = default;
            StatusMessage = "Couldn't change presence: " + ex.Message;
        }
    }

    private void ApplyPresence(IReadOnlyList<PresenceInfo> list)
    {
        var map = list.ToDictionary(p => p.UserId, StringComparer.OrdinalIgnoreCase);
        foreach (var item in _chatItems.Values)
        {
            if (item.AvatarUserId is { } id && map.TryGetValue(id, out var p))
            {
                item.Availability = p.Availability;
            }
        }

        foreach (var person in _personItems.Values)
        {
            if (map.TryGetValue(person.UserId, out var p))
            {
                person.Availability = p.Availability;
            }
        }

        if (Conversation is ConversationViewModel { PeerUserId: { } peer } chat && map.TryGetValue(peer, out var pp))
        {
            chat.PeerAvailability = pp.Availability;
        }

        if (MyUserId is { } me && map.TryGetValue(me, out var mine) && DateTimeOffset.UtcNow >= _myPresenceHoldUntil)
        {
            MyAvailability = mine.Availability;
        }
    }

    // ---------------- Sidebar ----------------

    private void ApplyChats(IReadOnlyList<ChatSummary> chats)
    {
        using var perf = PerfCounters.Measure("sidebar.apply_chats");
        var me = MyUserId;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in chats)
        {
            seen.Add(c.Id);
            if (_chatItems.TryGetValue(c.Id, out var vm))
            {
                vm.Update(c, me);
            }
            else
            {
                _chatItems[c.Id] = new ChatListItemViewModel(c, me);
            }
        }

        foreach (var stale in _chatItems.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _chatItems.Remove(stale);
        }

        if (Conversation is ConversationViewModel conv && chats.FirstOrDefault(c => c.Id == conv.ChatId) is { } current)
        {
            conv.UpdateChat(current);
        }

        RebuildSidebar(chats);
        UnreadCount = _chatItems.Values.Count(c => c.IsUnread);

        var peers = chats.Take(150).Select(c => c.Peer(me)?.UserId).OfType<string>().ToList();
        if (me is not null)
        {
            peers.Add(me);
        }

        _session?.Presence.Watch(peers);
    }

    /// <summary>Folders of the signed-in account, Favorites first (for the "Move to folder" menu).</summary>
    public IReadOnlyList<ChatFolder> Folders => _session?.Sync.Folders ?? [];

    private void RebuildSidebar(IReadOnlyList<ChatSummary>? ordered = null)
    {
        using var perf = PerfCounters.Measure("sidebar.rebuild");
        ordered ??= _session?.Sync.SortedChats() ?? [];
        var filter = FilterText;
        Func<ChatSummary, bool>? matches = string.IsNullOrWhiteSpace(filter)
            ? null
            : c => _chatItems.TryGetValue(c.Id, out var vm) && vm.Matches(filter);
        UpdateFolderTabs(ordered);
        var entries = ChatSidebarLayout.Build(ordered, Folders, MyUserId, matches, HasFolderTabs ? ActiveTabKey : null);

        var rows = new List<SidebarItemViewModel>(entries.Count + 8);
        var chatRows = new List<ChatListItemViewModel>(entries.Count);
        var seenHeaders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            switch (entry)
            {
                case SidebarHeaderEntry h:
                    if (!_headerItems.TryGetValue(h.Key, out var header))
                    {
                        header = new FolderHeaderViewModel(h.Key);
                        _headerItems[h.Key] = header;
                    }

                    header.Update(h);
                    seenHeaders.Add(h.Key);
                    rows.Add(header);
                    break;
                case SidebarChatEntry c when _chatItems.TryGetValue(c.Chat.Id, out var chat):
                    rows.Add(chat);
                    chatRows.Add(chat);
                    break;
            }
        }

        foreach (var stale in _headerItems.Keys.Where(k => !seenHeaders.Contains(k)).ToList())
        {
            _headerItems.Remove(stale);
        }

        var people = PeopleSearch.ShouldSearch(FilterText) && string.Equals(_peopleQuery, FilterText.Trim(), StringComparison.Ordinal)
            ? PeopleSearch.Filter(_peopleResults, MyUserId, chatRows.Select(c => c.Model.Kind == ChatKind.OneOnOne ? c.AvatarUserId : null))
            : [];
        var firstPerson = true;
        foreach (var user in people)
        {
            if (!_personItems.TryGetValue(user.Id, out var person))
            {
                person = new PersonResultViewModel(user) { Availability = _session?.Presence.Get(user.Id)?.Availability };
                _personItems[user.Id] = person;
            }

            person.SectionHeader = firstPerson ? "People in your organization" : null;
            firstPerson = false;
            rows.Add(person);
        }

        var selected = SelectedChat;
        var highlighted = SelectedSidebarItem;
        SyncList(SidebarItems, rows);
        if (highlighted is PersonResultViewModel && SidebarItems.Contains(highlighted))
        {
            SelectedSidebarItem = highlighted;
        }
        else if (selected is not null && SelectedSidebarItem is null && SidebarItems.Contains(selected))
        {
            SelectedSidebarItem = selected;
        }
    }

    // ---------------- Folder tabs ----------------

    /// <summary>The vertical folder strip (All, Favorites, user folders); empty when there are no folders, so the strip is hidden.</summary>
    public ObservableCollection<FolderTabViewModel> FolderTabs { get; } = [];

    public bool HasFolderTabs => FolderTabs.Count > 0;

    /// <summary>The tab whose chats the list shows: <see cref="ChatSidebarLayout.AllKey"/> or a folder id.</summary>
    [ObservableProperty]
    public partial string ActiveTabKey { get; set; } = ChatSidebarLayout.AllKey;

    partial void OnActiveTabKeyChanged(string value)
    {
        if (_suppressTabRebuild)
        {
            return;
        }

        foreach (var tab in FolderTabs)
        {
            tab.IsActive = tab.Key == value;
        }

        UpdateTabHighlight();

        RebuildSidebar();
        RememberActiveTab(value);
    }

    private void UpdateFolderTabs(IReadOnlyList<ChatSummary> ordered)
    {
        var entries = ChatSidebarLayout.Tabs(ordered, Folders, MyUserId);
        if (entries.Count > 0 && entries.All(t => t.Key != ActiveTabKey))
        {
            // The active folder was deleted: fall back to All without persisting the fallback.
            _suppressTabRebuild = true;
            ActiveTabKey = ChatSidebarLayout.AllKey;
            _suppressTabRebuild = false;
        }

        var userTabs = entries.Where(t => t.CanReorder).ToList();
        var tabs = new List<FolderTabViewModel>(entries.Count);
        foreach (var entry in entries)
        {
            if (!_tabItems.TryGetValue(entry.Key, out var tab))
            {
                tab = new FolderTabViewModel(entry.Key);
                _tabItems[entry.Key] = tab;
            }

            var index = userTabs.FindIndex(t => t.Key == entry.Key);
            tab.Update(entry, entry.Key == ActiveTabKey, index > 0, index >= 0 && index < userTabs.Count - 1);
            tabs.Add(tab);
        }

        foreach (var stale in _tabItems.Keys.Where(k => entries.All(t => t.Key != k)).ToList())
        {
            _tabItems.Remove(stale);
        }

        SyncList(FolderTabs, tabs);
        OnPropertyChanged(nameof(HasFolderTabs));
        UpdateTabHighlight();
    }

    [RelayCommand]
    private void SelectTab(FolderTabViewModel? tab)
    {
        if (tab is not null)
        {
            ShowChats(); // the nav column has no Chats button: any folder tab returns to the chat list
            ActiveTabKey = tab.Key;
            UpdateTabHighlight();
        }
    }

    /// <summary>Only the active tab is lit, and only while the chat list is what the window shows (not Calendar or a team).</summary>
    private void UpdateTabHighlight()
    {
        foreach (var tab in FolderTabs)
        {
            tab.IsHighlighted = tab.IsActive && IsChatRailSelected;
        }
    }

    /// <summary>Drag-reorder: moves a user folder so it ends up at <paramref name="targetUserIndex"/> among the user folders.</summary>
    public Task ReorderFolderAsync(string folderId, int targetUserIndex)
    {
        var user = FolderTabs.Where(t => t.CanReorder).ToList();
        var from = user.FindIndex(t => t.FolderId == folderId);
        var to = Math.Clamp(targetUserIndex, 0, Math.Max(0, user.Count - 1));
        return from < 0 || from == to || _session is not { } session
            ? Task.CompletedTask
            : RunFolderActionAsync(() => session.Sync.MoveFolderAsync(folderId, to - from));
    }

    // ---------------- Folders ----------------

    [RelayCommand]
    private Task ToggleFolderCollapsed(FolderHeaderViewModel? header) =>
        header is { IsFolder: true, FolderId: { } id } && _session is { } session && string.IsNullOrWhiteSpace(FilterText)
            ? RunFolderActionAsync(() => session.Sync.SetFolderCollapsedAsync(id, !header.IsCollapsed))
            : Task.CompletedTask;

    /// <summary>Creates a folder and, when <paramref name="chat"/> is given, moves that chat into it.</summary>
    public async Task<ChatFolder?> CreateFolderAsync(string name, ChatListItemViewModel? chat = null)
    {
        if (_session is not { } session || ChatFolder.NormalizeName(name) is null)
        {
            return null;
        }

        ChatFolder? folder = null;
        await RunFolderActionAsync(async () =>
        {
            folder = await session.Sync.CreateFolderAsync(name);
            if (chat is not null)
            {
                await session.Sync.MoveChatToFolderAsync(chat.Id, folder.Id);
            }
        });
        return folder;
    }

    public Task RenameFolderAsync(FolderHeaderViewModel header, string name) =>
        header is { IsUserFolder: true, FolderId: { } id } && _session is { } session && ChatFolder.NormalizeName(name) is not null
            ? RunFolderActionAsync(() => session.Sync.RenameFolderAsync(id, name))
            : Task.CompletedTask;

    /// <summary>Deletes a user folder (the caller confirms first); its chats return to Recent.</summary>
    public Task DeleteFolderAsync(FolderHeaderViewModel header) =>
        header is { IsUserFolder: true, FolderId: { } id } && _session is { } session
            ? RunFolderActionAsync(() => session.Sync.DeleteFolderAsync(id))
            : Task.CompletedTask;

    [RelayCommand]
    private Task MoveFolderUp(FolderHeaderViewModel? header) => MoveFolderAsync(header, -1);

    [RelayCommand]
    private Task MoveFolderDown(FolderHeaderViewModel? header) => MoveFolderAsync(header, 1);

    private Task MoveFolderAsync(FolderHeaderViewModel? header, int delta) =>
        header is { IsUserFolder: true, FolderId: { } id } && _session is { } session
            ? RunFolderActionAsync(() => session.Sync.MoveFolderAsync(id, delta))
            : Task.CompletedTask;

    /// <summary>Replaces a folder's auto-assign rules (null: none).</summary>
    public Task SetFolderRulesAsync(FolderHeaderViewModel header, FolderRuleSet? rules) =>
        header is { IsFolder: true, FolderId: { } id } && _session is { } session
            ? RunFolderActionAsync(() => session.Sync.SetFolderRulesAsync(id, rules))
            : Task.CompletedTask;

    /// <summary>The rules of the folder behind a header.</summary>
    public FolderRuleSet? RulesOf(FolderHeaderViewModel header) => Folders.FirstOrDefault(f => f.Id == header.FolderId)?.Rules;

    /// <summary>People from loaded chats (not the user), by name, for the rule editor's person picker.</summary>
    public IReadOnlyList<ChatMember> KnownPeople()
    {
        var me = MyUserId;
        return _chatItems.Values
            .SelectMany(c => c.Model.Members)
            .Where(m => m.UserId is not null && !string.Equals(m.UserId, me, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(m.DisplayName))
            .DistinctBy(m => m.UserId!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>Files a chat into a folder, or back to Recent when <paramref name="folderId"/> is null.</summary>
    public Task MoveChatToFolderAsync(ChatListItemViewModel chat, string? folderId) =>
        _session is { } session
            ? RunFolderActionAsync(() => session.Sync.MoveChatToFolderAsync(chat.Id, folderId))
            : Task.CompletedTask;

    /// <summary>Left on a chat row: collapses the folder it is in.</summary>
    public void CollapseFolderOf(ChatListItemViewModel chat)
    {
        if (!chat.IsHidden && chat.Model.EffectiveFolderId is { } id && _headerItems.TryGetValue(id, out var header) && !header.IsCollapsed)
        {
            ToggleFolderCollapsedCommand.Execute(header);
        }
    }

    /// <summary>Right on a sidebar row: expands the collapsed folder directly above it.</summary>
    public void ExpandFolderAbove(SidebarItemViewModel row)
    {
        var i = SidebarItems.IndexOf(row);
        for (var j = i - 1; j >= 0; j--)
        {
            if (SidebarItems[j] is FolderHeaderViewModel header)
            {
                if (header.IsCollapsed)
                {
                    ToggleFolderCollapsedCommand.Execute(header);
                }

                return;
            }
        }
    }

    private async Task RunFolderActionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ArgumentException or InvalidOperationException or OperationCanceledException)
        {
            _logger.LogWarning("Folder action failed: {Kind}", ex.GetType().Name);
            StatusMessage = "Couldn't update folders: " + ex.Message;
        }
    }

    // ---------------- People search (directory) ----------------

    private void CancelPeopleSearch()
    {
        _peopleCts?.Cancel();
        _peopleCts?.Dispose();
        _peopleCts = null;
        _peopleResults = [];
        _peopleQuery = string.Empty;
        _personItems.Clear();
        IsSearchingPeople = false;
        PeopleNotice = null;
    }

    /// <summary>Debounced GET /users?$search for the sidebar filter; a newer keystroke cancels the pending or running query.</summary>
    private async Task SearchPeopleDebouncedAsync(string filter)
    {
        if (_peopleCts is not null)
        {
            await _peopleCts.CancelAsync();
            _peopleCts.Dispose();
        }

        var cts = new CancellationTokenSource();
        _peopleCts = cts;
        var ct = cts.Token;
        var query = filter.Trim();
        if (!PeopleSearch.ShouldSearch(query) || _session is not { } session)
        {
            _peopleResults = [];
            _peopleQuery = string.Empty;
            _personItems.Clear();
            IsSearchingPeople = false;
            PeopleNotice = null;
            return;
        }

        try
        {
            await Task.Delay(300, ct);
            IsSearchingPeople = true;
            var users = await session.Graph.SearchUsersAsync(query, PeopleSearch.RequestSize, ct);
            if (ct.IsCancellationRequested || _session != session)
            {
                return;
            }

            _peopleResults = users.Select(GraphMapper.ToProfile).ToList();
            _peopleQuery = query;
            PeopleNotice = null;
            var keep = new HashSet<string>(_peopleResults.Select(u => u.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var stale in _personItems.Keys.Where(k => !keep.Contains(k)).ToList())
            {
                _personItems.Remove(stale);
            }

            RebuildSidebar();
            _ = RefreshPeoplePresenceAsync(session, [.. _personItems.Keys], ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (GraphServiceException ex)
        {
            PeopleNotice = ex.IsForbidden
                ? "People search needs User.ReadBasic.All, which isn't consented."
                : "People search failed (" + (int)ex.StatusCode + ").";
            _logger.LogInformation("People search failed: {Status}", (int)ex.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or AuthenticationRequiredException)
        {
            PeopleNotice = "People search failed. Check your connection.";
            _logger.LogInformation("People search failed: {Kind}", ex.GetType().Name);
        }
        finally
        {
            if (_peopleCts == cts)
            {
                IsSearchingPeople = false;
            }
        }
    }

    /// <summary>One getPresencesByUserId call for the people shown; a failure just leaves their avatars without a presence dot.</summary>
    private async Task RefreshPeoplePresenceAsync(AppSession session, IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return;
        }

        try
        {
            var list = await session.Graph.GetPresencesAsync(ids, ct);
            if (!ct.IsCancellationRequested && _session == session)
            {
                foreach (var p in list)
                {
                    if (p.Id is { } id && _personItems.TryGetValue(id, out var person))
                    {
                        person.Availability = p.Availability;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or OperationCanceledException)
        {
            _logger.LogDebug("People presence lookup skipped: {Kind}", ex.GetType().Name);
        }
    }

    /// <summary>Opens the existing 1:1 chat with a directory user, or creates it (POST /chats returns the existing 1:1 chat if there is one).</summary>
    [RelayCommand]
    private async Task OpenPerson(PersonResultViewModel? person)
    {
        if (person is null || _session is not { } session || person.IsOpening)
        {
            return;
        }

        var existing = _chatItems.Values.FirstOrDefault(c =>
            c.Model.Kind == ChatKind.OneOnOne && string.Equals(c.AvatarUserId, person.UserId, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SelectChatById(existing.Id);
            return;
        }

        person.IsOpening = true;
        try
        {
            var chat = await session.Sync.CreateChatAsync([person.UserId], null);
            if (_session != session)
            {
                return;
            }

            for (var i = 0; i < 40 && !_chatItems.ContainsKey(chat.Id); i++)
            {
                await Task.Delay(50);
            }

            if (!_chatItems.ContainsKey(chat.Id) && !ShowHiddenChats)
            {
                // The existing 1:1 chat may be hidden; hidden chats are only listed with "Show hidden chats".
                ShowHiddenChats = true;
                for (var i = 0; i < 40 && !_chatItems.ContainsKey(chat.Id); i++)
                {
                    await Task.Delay(50);
                }
            }

            FilterText = string.Empty;
            SelectChatById(chat.Id);
        }
        catch (GraphServiceException ex)
        {
            StatusMessage = ex.IsForbidden
                ? "You don't have permission to create chats (Chat.Create or Chat.ReadWrite is required)."
                : "Couldn't open a chat with " + person.DisplayName + ": " + ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            StatusMessage = "Couldn't open a chat with " + person.DisplayName + ". Check your connection.";
        }
        finally
        {
            person.IsOpening = false;
        }
    }

    internal static void SyncList<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
        where T : class =>
        ListSync.Apply(target, desired, target.Move);

    [RelayCommand]
    private async Task ToggleFavorite(ChatListItemViewModel? item)
    {
        if (item is null || _session is null)
        {
            return;
        }

        await _session.Sync.SetFavoriteAsync(item.Id, !item.IsFavorite);
    }

    [RelayCommand]
    private async Task ToggleHidden(ChatListItemViewModel? item)
    {
        if (item is null || _session is null)
        {
            return;
        }

        try
        {
            await _session.Sync.SetHiddenAsync(item.Id, !item.IsHidden);
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            StatusMessage = (item.IsHidden ? "Couldn't unhide the chat: " : "Couldn't hide the chat: ") + ex.Message;
        }
    }

    /// <summary>Lists hidden chats in a "Hidden" section at the bottom of the chat list.</summary>
    [ObservableProperty]
    public partial bool ShowHiddenChats { get; set; }

    partial void OnShowHiddenChatsChanged(bool value)
    {
        if (_session is { } session)
        {
            session.Sync.IncludeHidden = value;
            session.Sync.RefreshChatList();
        }
    }

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarCollapsed = !IsSidebarCollapsed;

    [RelayCommand]
    private void ToggleSettings() => IsSettingsOpen = !IsSettingsOpen;

    // ---------------- Message search ----------------

    [RelayCommand]
    private void OpenSearch()
    {
        if (Search is null)
        {
            return;
        }

        IsSettingsOpen = false;
        IsSearchOpen = true;
    }

    [RelayCommand]
    private void CloseSearch() => IsSearchOpen = false;

    public async Task<string> ResolveConversationNameAsync(MessageSearchHit hit)
    {
        if (!hit.IsChannel)
        {
            return hit.ChatId is { } id && _chatItems.TryGetValue(id, out var chat) ? chat.Title : "Chat";
        }

        var teamName = Teams.FirstOrDefault(t => t.Id == hit.TeamId)?.DisplayName ?? hit.TeamName ?? "Team";
        var channelName = hit.ChannelName ?? "Channel";
        if (_session is { } session && TeamsEnabled)
        {
            try
            {
                if (!_channelNameCache.TryGetValue(hit.TeamId!, out var channels))
                {
                    channels = await session.Channels.LoadCachedChannelsAsync(hit.TeamId!);
                    _channelNameCache[hit.TeamId!] = channels;
                }

                channelName = channels.FirstOrDefault(c => c.Id == hit.ChannelId)?.DisplayName ?? channelName;
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
            {
                _logger.LogInformation("Channel name lookup failed: {Kind}", ex.GetType().Name);
            }
        }

        return teamName + " › " + channelName;
    }

    public async Task<string?> OpenSearchHitAsync(MessageSearchHit hit)
    {
        if (_session is null)
        {
            return "Not signed in.";
        }

        if (hit.IsChannel)
        {
            if (!TeamsEnabled)
            {
                return "Teams & channels are turned off, so channel results can't be opened here.";
            }

            if (Teams.All(t => t.Id != hit.TeamId))
            {
                return "That team isn't in your team list (you may no longer be a member).";
            }

            IsSettingsOpen = false;
            await NavigateToChannelAsync(hit.TeamId!, hit.ChannelId!, hit.ThreadRootId);
            return Conversation is ChannelViewModel cv && cv.Channel.Id == hit.ChannelId
                ? null
                : "That channel couldn't be opened (it may be private or you may no longer be a member).";
        }

        if (hit.ChatId is not { } chatId)
        {
            return "This result has no chat to open.";
        }

        if (!_chatItems.ContainsKey(chatId) && !ShowHiddenChats)
        {
            // Hidden chats are only in the list when "Show hidden chats" is on.
            ShowHiddenChats = true;
            for (var i = 0; i < 40 && !_chatItems.ContainsKey(chatId); i++)
            {
                await Task.Delay(50);
            }
        }

        if (!_chatItems.ContainsKey(chatId))
        {
            return "That chat isn't in your chat list yet. It may be older than the chats loaded so far.";
        }

        IsSettingsOpen = false;
        SelectChatById(chatId);
        return null;
    }

    [RelayCommand]
    private void SelectNextChat(string? direction)
    {
        if (IsTeamView)
        {
            if (Channels.Count > 0)
            {
                var c = SelectedChannel is null ? -1 : Channels.IndexOf(SelectedChannel);
                c = direction == "up" ? Math.Max(0, c - 1) : Math.Min(Channels.Count - 1, c + 1);
                SelectedChannel = Channels[c];
            }

            return;
        }

        // Alt+Up/Down moves between chats only; directory people open with Enter or a click.
        var chats = SidebarItems.OfType<ChatListItemViewModel>().ToList();
        if (chats.Count == 0)
        {
            return;
        }

        var idx = SelectedChat is null ? -1 : chats.IndexOf(SelectedChat);
        idx = direction == "up" ? Math.Max(0, idx - 1) : Math.Min(chats.Count - 1, idx + 1);
        SelectedChat = chats[idx];
    }

    /// <summary>Enter in the filter box: opens the first row (a chat, or the first person when no chat matches).</summary>
    public void OpenFirstSidebarItem()
    {
        switch (SidebarItems.FirstOrDefault(i => i is not FolderHeaderViewModel))
        {
            case ChatListItemViewModel chat:
                SelectedChat = chat;
                break;
            case PersonResultViewModel person:
                SelectedSidebarItem = person;
                OpenPersonCommand.Execute(person);
                break;
        }
    }

    public NewChatViewModel? CreateNewChatViewModel() =>
        _session is null ? null : new NewChatViewModel(_session, chat => _dispatcher.BeginInvoke(() => SelectChatById(chat.Id)));

    public void SelectChatById(string chatId)
    {
        if (_chatItems.TryGetValue(chatId, out var item))
        {
            if (IsTeamView)
            {
                SelectedTeam = null;
            }

            if (!SidebarItems.Contains(item))
            {
                FilterText = string.Empty;
            }

            // A chat in a collapsed folder: expand the folder so the row can be highlighted (the rebuild re-selects it).
            if (!item.IsHidden && item.Model.EffectiveFolderId is { } folderId && _headerItems.TryGetValue(folderId, out var header) && header.IsCollapsed)
            {
                ToggleFolderCollapsedCommand.Execute(header);
            }

            SelectedChat = item;
            SelectedSidebarItem = item;
        }
    }

    private async Task OpenChatAsync(ChatListItemViewModel? item)
    {
        if (_session is null || _suppressNavigation || IsTeamView)
        {
            return;
        }

        if (item is null)
        {
            Conversation = null;
            await _session.Sync.SetActiveChatAsync(null);
            return;
        }

        if (Conversation is ConversationViewModel current && current.ChatId == item.Id)
        {
            return;
        }

        IsSettingsOpen = false;
        var conv = new ConversationViewModel(item.Model, _session.Sync, _logger)
        {
            CanAttachFiles = IsDevPreview || (_config?.HasChatFileAccess ?? false),
            PeerAvailability = item.Availability,
            IsWindowForeground = () => _isForeground,
            KnownPeopleProvider = KnownPeople,
        };
        Conversation = conv;
        using (PerfCounters.Measure("chat.open_load"))
        {
            await conv.LoadAsync();
        }
    }

    // ---------------- Window state / notifications ----------------

    /// <summary>
    /// Sync events arrive on a background thread: the render models (sanitized documents, plain text, reaction chips) are built right there,
    /// in the order the events were raised, and the dispatcher only assigns them. Applying in queue order keeps updates in order.
    /// </summary>
    private void ApplyOnUiThread(AppSession session, MessagesUpdate update)
    {
        var prepared = Conversation?.Prepare(update);
        _dispatcher.BeginInvoke(() =>
        {
            if (_session == session)
            {
                Conversation?.Apply(update, prepared);
            }
        });
    }

    /// <summary>The window is shown (true) or hidden to the tray (false). A hidden window stops polling the open chat.</summary>
    public void SetWindowVisible(bool visible)
    {
        _isWindowVisible = visible;
        if (_session is { } s)
        {
            s.Sync.IsWindowVisible = visible;
        }
    }

    public void SetForeground(bool foreground)
    {
        _isForeground = foreground;
        if (_session is { } s)
        {
            s.Sync.IsForeground = foreground;
            s.Presence.IsForeground = foreground;
            s.Channels.IsForeground = foreground;
            if (foreground && Conversation is ConversationViewModel conv)
            {
                _ = conv.MarkReadAsync();
            }
        }
    }

    private void Notify(ChatActivity activity)
    {
        if (!_settings.Current.NotificationsEnabled || _toasts is null)
        {
            return;
        }

        if (_isForeground && Conversation is ConversationViewModel open && open.ChatId == activity.Chat.Id)
        {
            return;
        }

        var title = activity.Chat.Kind == ChatKind.OneOnOne
            ? activity.SenderName
            : $"{activity.SenderName} in {activity.Chat.DisplayTitle(MyUserId)}";
        var body = _settings.Current.NotificationPreview ? activity.Preview : "New message";
        _toasts.Show(title, body, activity.Chat.Id, activity.Chat.Id);
    }

    [ObservableProperty]
    public partial string? NotificationStatusText { get; set; }

    [RelayCommand]
    private void SendTestNotification()
    {
        if (_toasts is null)
        {
            NotificationStatusText = "Notifications are not available on this system.";
            return;
        }

        _toasts.Initialize();
        NotificationStatusText = _toasts.Status switch
        {
            ToastStatus.DisabledInWindows => "Windows has notifications turned off for TeamsFast (or Do not disturb / Focus is on). Open Windows notification settings to allow them.",
            ToastStatus.DisabledByPolicy => "Notifications are turned off by your organisation's policy.",
            _ => "Test notification sent. If you don't see it, check Windows Focus / Do not disturb.",
        };
        _toasts.Show("TeamsFast", "Notifications are working.", string.Empty, "test");
    }

    [RelayCommand]
    private static void OpenNotificationSettings() =>
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:notifications") { UseShellExecute = true });

    private void ActivateFromNotification(string argument)
    {
        ShowWindowRequested?.Invoke(this, EventArgs.Empty);
        if (argument.StartsWith(CalendarToastPrefix, StringComparison.Ordinal))
        {
            ShowCalendar();
        }
        else if (ConversationKey.TryParse(argument, out var teamId, out var channelId, out var rootId))
        {
            _ = NavigateToChannelAsync(teamId, channelId, rootId);
        }
        else
        {
            SelectChatById(argument);
        }
    }

    // ---------------- Teams & channels ----------------

    [RelayCommand]
    private void ShowChats()
    {
        IsSettingsOpen = false;
        IsCalendarOpen = false;
        if (IsSidebarCollapsed)
        {
            IsSidebarCollapsed = false;
        }

        SelectedTeam = null;
    }

    private async Task LoadTeamsAsync(AppSession session)
    {
        if (!TeamsEnabled)
        {
            var missing = _config?.MissingTeamsScopes ?? AppConfig.TeamsReadScopes;
            TeamsNotice = "Teams & channels are off. Add " + string.Join(", ", missing)
                + " to GRAPH_SCOPES (optional: " + string.Join(", ", AppConfig.TeamsOptionalScopes)
                + "), grant consent in the app registration, then restart.";
            return;
        }

        try
        {
            ApplyTeams(await session.Channels.LoadCachedTeamsAsync());
            var fresh = await session.Channels.RefreshTeamsAsync();
            if (_session == session)
            {
                ApplyTeams(fresh);
                TeamsNotice = fresh.Count == 0 ? "You are not a member of any team." : null;
            }
        }
        catch (GraphServiceException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden)
        {
            TeamsNotice = "Listing teams was denied (Team.ReadBasic.All not consented). Ask your administrator to grant consent.";
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogInformation("Teams refresh failed: {Kind}", ex.GetType().Name);
        }
    }

    private void ApplyTeams(IReadOnlyList<TeamInfo> teams)
    {
        var existing = Teams.ToDictionary(t => t.Id, StringComparer.Ordinal);
        var desired = new List<TeamItemViewModel>();
        foreach (var t in teams)
        {
            if (existing.TryGetValue(t.Id, out var vm))
            {
                vm.Update(t);
            }
            else
            {
                vm = new TeamItemViewModel(t);
            }

            desired.Add(vm);
        }

        var selected = SelectedTeam;
        _suppressNavigation = true;
        try
        {
            SyncList(Teams, desired);
            if (selected is not null && !Teams.Contains(selected))
            {
                SelectedTeam = null;
            }
        }
        finally
        {
            _suppressNavigation = false;
        }
    }

    private async Task OpenTeamAsync(TeamItemViewModel? team)
    {
        if (_session is not { } session || _suppressNavigation)
        {
            return;
        }

        StopActivitySweep();
        if (team is null)
        {
            IsTeamView = false;
            _suppressNavigation = true;
            try
            {
                SelectedChannel = null;
            }
            finally
            {
                _suppressNavigation = false;
            }

            Channels.Clear();
            await session.Channels.SetActiveChannelAsync(null, null);
            Conversation = null;
            await OpenChatAsync(SelectedChat);
            return;
        }

        IsSettingsOpen = false;
        IsTeamView = true;
        await session.Sync.SetActiveChatAsync(null);
        try
        {
            ApplyChannels(await session.Channels.LoadCachedChannelsAsync(team.Id));
            SelectInitialChannel(team);
            var fresh = await session.Channels.RefreshChannelsAsync(team.Id);
            if (_session == session && SelectedTeam == team)
            {
                ApplyChannels(fresh);
                SelectInitialChannel(team);
                StartActivitySweep(session, team);
            }
        }
        catch (GraphServiceException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound)
        {
            StatusMessage = "This team's channels can't be listed (Channel.ReadBasic.All not consented, or no longer a member).";
        }
        catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException or TaskCanceledException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            _logger.LogInformation("Channel refresh failed: {Kind}", ex.GetType().Name);
        }
    }

    private void SelectInitialChannel(TeamItemViewModel team)
    {
        if (SelectedChannel is not null && Channels.Contains(SelectedChannel))
        {
            return;
        }

        SelectedChannel = (_lastChannelByTeam.TryGetValue(team.Id, out var last) ? Channels.FirstOrDefault(c => c.Id == last) : null)
            ?? Channels.FirstOrDefault();
    }

    private void ApplyChannels(IReadOnlyList<ChannelInfo> channels)
    {
        var existing = Channels.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var desired = new List<ChannelItemViewModel>();
        foreach (var c in channels)
        {
            if (existing.TryGetValue(c.Id, out var vm))
            {
                vm.Update(c);
            }
            else
            {
                vm = new ChannelItemViewModel(c);
            }

            desired.Add(vm);
        }

        var selected = SelectedChannel;
        _suppressNavigation = true;
        try
        {
            SyncList(Channels, desired);
            if (selected is not null && !Channels.Contains(selected))
            {
                SelectedChannel = null;
            }
        }
        finally
        {
            _suppressNavigation = false;
        }
    }

    private async Task OpenChannelAsync(ChannelItemViewModel? previous, ChannelItemViewModel? item)
    {
        if (_session is not { } session || _suppressNavigation || !IsTeamView || SelectedTeam is not { } team)
        {
            return;
        }

        try
        {
            if (previous is not null)
            {
                await session.Channels.MarkChannelViewedAsync(team.Id, previous.Id);
            }

            if (item is null)
            {
                Conversation = null;
                await session.Channels.SetActiveChannelAsync(null, null);
                return;
            }

            if (Conversation is ChannelViewModel open && open.Channel.Id == item.Id)
            {
                return;
            }

            _lastChannelByTeam[team.Id] = item.Id;
            item.HasNewActivity = false;
            UpdateTeamActivity(team);
            var vm = new ChannelViewModel(team.Model, item.Model, session.Channels, _logger)
            {
                // Channel uploads need the optional Files.ReadWrite.All; without it the attach button is simply hidden.
                CanAttachFiles = IsDevPreview || (_config?.HasChannelFileAccess ?? false),
                KnownPeopleProvider = KnownPeople,
            };
            Conversation = vm;
            await vm.LoadAsync();
            await session.Channels.MarkChannelViewedAsync(team.Id, item.Id);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            _logger.LogWarning("Channel open failed: {Kind}", ex.GetType().Name);
        }
    }

    private async Task NavigateToChannelAsync(string teamId, string channelId, string? rootId)
    {
        if (Teams.FirstOrDefault(t => t.Id == teamId) is not { } team)
        {
            return;
        }

        if (SelectedTeam != team)
        {
            _lastChannelByTeam[teamId] = channelId;
            SelectedTeam = team;
        }
        else if (Channels.FirstOrDefault(c => c.Id == channelId) is { } channel)
        {
            SelectedChannel = channel;
        }

        for (var i = 0; i < 50 && !(Conversation is ChannelViewModel cv && cv.Channel.Id == channelId); i++)
        {
            await Task.Delay(50);
        }

        // A channel opened for the first time has no cached posts until its first page arrives, so retry for a few seconds.
        for (var i = 0; rootId is not null && i < 40 && Conversation is ChannelViewModel target && target.Channel.Id == channelId; i++)
        {
            if (await target.OpenThreadByIdAsync(rootId))
            {
                return;
            }

            await Task.Delay(150);
        }
    }

    /// <summary>
    /// Marks channels of the open team that have activity since they were last opened here. One request per channel,
    /// sequential, every two minutes while the window is focused; channels never opened before are baselined first.
    /// </summary>
    private void StartActivitySweep(AppSession session, TeamItemViewModel team)
    {
        StopActivitySweep();
        var cts = new CancellationTokenSource();
        _activitySweep = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                var viewed = new Dictionary<string, DateTimeOffset>(await session.Channels.GetLastViewedAsync(team.Id), StringComparer.Ordinal);
                var channels = Channels.Select(c => c.Model).Take(40).ToList();
                foreach (var c in channels.Where(c => !viewed.ContainsKey(c.Id)))
                {
                    await session.Channels.MarkChannelViewedAsync(team.Id, c.Id);
                }

                while (!cts.IsCancellationRequested)
                {
                    viewed = new Dictionary<string, DateTimeOffset>(await session.Channels.GetLastViewedAsync(team.Id), StringComparer.Ordinal);
                    foreach (var c in channels)
                    {
                        if (cts.IsCancellationRequested)
                        {
                            return;
                        }

                        if (!_isForeground || await _dispatcher.InvokeAsync(() => SelectedChannel?.Id == c.Id))
                        {
                            continue;
                        }

                        var latest = await session.Channels.GetLatestActivityAsync(team.Id, c.Id);
                        var isNew = latest is { } l && viewed.TryGetValue(c.Id, out var seen) && l > seen;
                        await _dispatcher.InvokeAsync(() =>
                        {
                            if (Channels.FirstOrDefault(x => x.Id == c.Id) is { } item && SelectedChannel != item)
                            {
                                item.HasNewActivity = isNew;
                                UpdateTeamActivity(team);
                            }
                        });
                        await Task.Delay(250, cts.Token);
                    }

                    await Task.Delay(TimeSpan.FromMinutes(2), cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is GraphServiceException or HttpRequestException or AuthenticationRequiredException
                or Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
            {
                _logger.LogInformation("Channel activity sweep stopped: {Kind}", ex.GetType().Name);
            }
        });
    }

    private void StopActivitySweep()
    {
        _activitySweep?.Cancel();
        _activitySweep?.Dispose();
        _activitySweep = null;
    }

    private void NotifyChannel(ChannelActivity activity)
    {
        if (!_settings.Current.NotificationsEnabled || _toasts is null)
        {
            return;
        }

        if (_isForeground && Conversation is ChannelViewModel open && open.Team.Id == activity.TeamId && open.Channel.Id == activity.ChannelId)
        {
            return;
        }

        var channelName = Channels.FirstOrDefault(c => c.Id == activity.ChannelId)?.DisplayName ?? "a channel";
        var title = activity.RootId is null ? $"{activity.SenderName} in {channelName}" : $"{activity.SenderName} replied in {channelName}";
        var body = _settings.Current.NotificationPreview ? activity.Preview : "New channel message";
        _toasts.Show(title, body, activity.ConversationKey, activity.ConversationKey);
    }

    private void SetConnection(ConnectionState state)
    {
        Connection = state;
        ConnectionText = state switch
        {
            ConnectionState.Online => "Connected",
            ConnectionState.Connecting => "Connecting…",
            ConnectionState.Offline => "Offline — showing cached messages",
            ConnectionState.Throttled => "Microsoft Graph is throttling requests — retrying",
            ConnectionState.AuthenticationRequired => "Sign-in required",
            _ => state.ToString(),
        };
        if (state == ConnectionState.AuthenticationRequired)
        {
            NeedsReauthentication = true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopSessionAsync();
    }
}
