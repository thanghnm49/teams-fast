using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TeamsFast.App.Services;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Graph;

namespace TeamsFast.App.ViewModels;

public sealed partial class UserResultViewModel(UserProfile user) : ObservableObject
{
    public UserProfile User { get; } = user;

    public string Secondary => PeopleSearch.Secondary(User);
}

/// <summary>Directory search (GET /users?$search) and chat creation (POST /chats).</summary>
public sealed partial class NewChatViewModel : ObservableObject
{
    private readonly AppSession _session;
    private readonly Action<ChatSummary> _onCreated;
    private CancellationTokenSource? _searchCts;

    public NewChatViewModel(AppSession session, Action<ChatSummary> onCreated)
    {
        _session = session;
        _onCreated = onCreated;
    }

    public event EventHandler<bool>? CloseRequested;

    public ObservableCollection<UserResultViewModel> Results { get; } = [];

    public ObservableCollection<UserResultViewModel> Selected { get; } = [];

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Topic { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    public partial bool IsCreating { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    public bool IsGroup => Selected.Count > 1;

    partial void OnQueryChanged(string value) => _ = SearchDebouncedAsync(value);

    [RelayCommand]
    private void Toggle(UserResultViewModel? user)
    {
        if (user is null || string.Equals(user.User.Id, _session.Sync.Me.UserId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var existing = Selected.FirstOrDefault(s => s.User.Id == user.User.Id);
        if (existing is not null)
        {
            Selected.Remove(existing);
        }
        else
        {
            Selected.Add(user);
        }

        OnPropertyChanged(nameof(IsGroup));
        CreateCommand.NotifyCanExecuteChanged();
    }

    private bool CanCreate() => Selected.Count > 0 && !IsCreating;

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task Create()
    {
        IsCreating = true;
        Error = null;
        try
        {
            var chat = await _session.Sync.CreateChatAsync(Selected.Select(s => s.User.Id).ToList(), IsGroup ? Topic : null);
            _onCreated(chat);
            CloseRequested?.Invoke(this, true);
        }
        catch (GraphServiceException ex)
        {
            Error = ex.IsForbidden
                ? "You don't have permission to create chats (Chat.Create or Chat.ReadWrite is required)."
                : "Couldn't create the chat: " + ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or AuthenticationRequiredException or TaskCanceledException)
        {
            Error = "Couldn't create the chat. Check your connection and sign-in.";
        }
        finally
        {
            IsCreating = false;
        }
    }

    private async Task SearchDebouncedAsync(string query)
    {
        if (_searchCts is not null)
        {
            await _searchCts.CancelAsync();
        }

        _searchCts = new CancellationTokenSource();
        var ct = _searchCts.Token;
        try
        {
            await Task.Delay(300, ct);
            if (query.Trim().Length < 2)
            {
                Results.Clear();
                return;
            }

            IsSearching = true;
            Error = null;
            var users = await _session.Graph.SearchUsersAsync(query, 25, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            Results.Clear();
            foreach (var u in users.Where(u => !string.Equals(u.Id, _session.Sync.Me.UserId, StringComparison.OrdinalIgnoreCase)))
            {
                Results.Add(new UserResultViewModel(GraphMapper.ToProfile(u)));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (GraphServiceException ex)
        {
            Error = ex.IsForbidden ? "Directory search requires User.ReadBasic.All." : "Search failed: " + ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or AuthenticationRequiredException)
        {
            Error = "Search failed. Check your connection.";
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsSearching = false;
            }
        }
    }
}
