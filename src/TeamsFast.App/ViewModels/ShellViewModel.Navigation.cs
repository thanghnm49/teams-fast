using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TeamsFast.App.Services;
using TeamsFast.Core.Models;

namespace TeamsFast.App.ViewModels;

/// <summary>Milestone G2 polish: Ctrl+1..9 folder jumps, the last open chat per account, and the per-team activity badge.</summary>
public sealed partial class ShellViewModel
{
    /// <summary>Key in the account's encrypted cache (kv) that remembers the last open chat. Never in settings.json.</summary>
    internal const string LastChatKey = "ui.lastChat";

    /// <summary>
    /// Ctrl+1..9: jumps to the Nth folder (Favorites counts as the first when it is shown): expands it and opens its first chat.
    /// Does nothing while filtering, in team view, or when there is no such folder.
    /// </summary>
    [RelayCommand]
    private async Task JumpToFolder(string? number)
    {
        if (IsTeamView || !int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            || n < 1 || !string.IsNullOrWhiteSpace(FilterText) || _session is not { } session)
        {
            return;
        }

        var headers = SidebarItems.OfType<FolderHeaderViewModel>().Where(h => h.IsFolder).ToList();
        if (n > headers.Count)
        {
            return;
        }

        var header = headers[n - 1];
        if (header.IsCollapsed && header.FolderId is { } id)
        {
            await RunFolderActionAsync(() => session.Sync.SetFolderCollapsedAsync(id, false));
        }

        var first = SidebarItems.OfType<ChatListItemViewModel>().FirstOrDefault(c => !c.IsHidden && c.Model.EffectiveFolderId == header.FolderId);
        if (first is not null)
        {
            SelectedChat = first;
        }
    }

    private void RememberLastChat(ChatListItemViewModel? chat)
    {
        if (chat is not null && _session is { } session)
        {
            _ = SaveLastChatAsync(session, chat.Id);
        }
    }

    private async Task SaveLastChatAsync(AppSession session, string chatId)
    {
        try
        {
            await session.Database.SetValueAsync(LastChatKey, chatId);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
        {
            _logger.LogDebug("Could not remember the last chat: {Kind}", ex.GetType().Name);
        }
    }

    /// <summary>Re-opens the chat that was open when this account was last used, if it is still in the list.</summary>
    private async Task RestoreLastChatAsync(AppSession session)
    {
        string? id;
        try
        {
            id = await session.Database.GetValueAsync(LastChatKey);
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or ObjectDisposedException)
        {
            return;
        }

        if (id is null || _session != session || SelectedChat is not null || IsTeamView || !_chatItems.TryGetValue(id, out var chat) || chat.IsHidden)
        {
            return;
        }

        if (chat.Model.EffectiveFolderId is { } folder && _headerItems.TryGetValue(folder, out var header) && header.IsCollapsed)
        {
            // A chat in a collapsed folder is not a row, so it could not be selected: expand the folder.
            await RunFolderActionAsync(() => session.Sync.SetFolderCollapsedAsync(folder, false));
        }

        SelectedChat = chat;
    }

    /// <summary>Recomputes the rail badge of the open team from its channels' activity dots.</summary>
    private void UpdateTeamActivity(TeamItemViewModel team)
    {
        if (SelectedTeam == team)
        {
            team.NewChannelCount = Channels.Count(c => c.HasNewActivity);
        }
    }
}
