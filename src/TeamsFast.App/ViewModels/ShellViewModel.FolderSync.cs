using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using TeamsFast.App.Services;
using TeamsFast.Core.Configuration;
using TeamsFast.Sync;

namespace TeamsFast.App.ViewModels;

/// <summary>"Sync folders through OneDrive" (Milestone G2): opt-in, off by default.</summary>
public sealed partial class ShellViewModel
{
    /// <summary>Folder sync needs Files.ReadWrite (or Files.ReadWrite.AppFolder) for the app's OneDrive folder.</summary>
    public bool IsFolderSyncAvailable => IsDevPreview || (_config?.HasFolderSyncAccess ?? false);

    /// <summary>"Last synced 10:32", "Offline, will retry", … shown under the Settings toggle.</summary>
    [ObservableProperty]
    public partial string? FolderSyncStatus { get; private set; }

    /// <summary>Called by Settings when the toggle changes.</summary>
    internal async Task SetFolderSyncEnabledAsync(bool enabled)
    {
        if (_session is not { } session)
        {
            return;
        }

        if (enabled)
        {
            StartFolderSync(session);
        }
        else
        {
            await session.StopFolderSyncAsync();
            FolderSyncStatus = null;
        }
    }

    private void StartFolderSyncIfEnabled(AppSession session)
    {
        OnPropertyChanged(nameof(IsFolderSyncAvailable));
        if (_settings.Current.SyncFoldersOneDrive)
        {
            StartFolderSync(session);
        }
    }

    private void StartFolderSync(AppSession session)
    {
        if (!IsFolderSyncAvailable)
        {
            FolderSyncStatus = "Needs the " + AppConfig.ChatFilesScope + " permission (or " + AppConfig.AppFolderScope + ").";
            return;
        }

        var service = session.FolderSync ?? session.StartFolderSync(_loggers);
        service.StatusChanged -= OnFolderSyncStatusChanged;
        service.StatusChanged += OnFolderSyncStatusChanged;
        service.SyncNow();
        UpdateFolderSyncStatus(service);
    }

    private void OnFolderSyncStatusChanged(object? sender, EventArgs e) =>
        _dispatcher.BeginInvoke(() =>
        {
            if (sender is FolderSyncService s && _session?.FolderSync == s)
            {
                UpdateFolderSyncStatus(s);
            }
        });

    private void UpdateFolderSyncStatus(FolderSyncService s) =>
        FolderSyncStatus = s.State switch
        {
            FolderSyncState.Syncing => "Syncing…",
            FolderSyncState.UpToDate => s.LastSyncedAt is { } at
                ? "Last synced " + at.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)
                : "Up to date",
            FolderSyncState.Retrying => "Can't reach OneDrive right now; will retry. Folders keep working on this PC.",
            FolderSyncState.NoAccess => "OneDrive refused access. Check that " + AppConfig.ChatFilesScope + " is consented and your OneDrive is set up.",
            FolderSyncState.NeedsUpdate => "Folders were synced by a newer TeamsFast. Update this PC to keep syncing.",
            FolderSyncState.SignInRequired => "Sign in again to sync folders.",
            _ => null,
        };

#if DEBUG
    /// <summary>Dev preview: folder sync on for this run, against the fake app folder; waits for the first round.</summary>
    internal async Task RunDevPreviewFolderSyncAsync()
    {
        Settings.EnableFolderSyncForPreview();
        for (var i = 0; i < 50 && _session?.FolderSync is { State: FolderSyncState.Syncing }; i++)
        {
            await Task.Delay(100);
        }
    }
#endif
}
