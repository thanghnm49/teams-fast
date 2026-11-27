using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using TeamsFast.Core.Abstractions;
using TeamsFast.Core.Html;
using TeamsFast.Core.Models;
using TeamsFast.Graph;

namespace TeamsFast.App.ViewModels;

/// <summary>Where a search hit lives, resolved by the shell from the local chat list and team/channel cache.</summary>
public interface ISearchNavigator
{
    /// <summary>Display name of the hit's chat or "Team › Channel".</summary>
    Task<string> ResolveConversationNameAsync(MessageSearchHit hit);

    /// <summary>Opens the hit's chat, or its channel and thread. Returns an error to show, or null on success.</summary>
    Task<string?> OpenSearchHitAsync(MessageSearchHit hit);
}

/// <summary>One row of the message search results.</summary>
public sealed partial class SearchResultViewModel : ObservableObject
{
    public SearchResultViewModel(MessageSearchHit hit)
    {
        Hit = hit;
        TimeText = FormatTime(hit.CreatedAt);
        FullTimeText = hit.CreatedAt?.ToLocalTime().ToString("F", CultureInfo.CurrentCulture) ?? string.Empty;
        ConversationName = hit.IsChannel ? hit.ChannelName ?? "Channel" : "Chat";
        AccessibleText = $"{hit.SenderName}, {TimeText}: {SearchSnippet.ToPlainText(hit.Snippet)}";
    }

    public MessageSearchHit Hit { get; }

    public string SenderName => Hit.SenderName;

    public string? Subject => Hit.Subject;

    public IReadOnlyList<TextInline> Snippet => Hit.Snippet;

    public bool IsChannel => Hit.IsChannel;

    /// <summary>"#" for channel messages, otherwise the Segoe Fluent chat glyph.</summary>
    public string Icon => Hit.IsChannel ? "#" : "";

    public string TimeText { get; }

    public string FullTimeText { get; }

    public string AccessibleText { get; }

    [ObservableProperty]
    public partial string ConversationName { get; set; }

    internal static string FormatTime(DateTimeOffset? t)
    {
        if (t is not { } value)
        {
            return string.Empty;
        }

        var local = value.ToLocalTime();
        var now = DateTimeOffset.Now;
        var culture = CultureInfo.CurrentCulture;
        if (local.Date == now.Date)
        {
            return local.ToString("t", culture);
        }

        return local.Year == now.Year
            ? local.ToString("d MMM", culture) + " " + local.ToString("t", culture)
            : local.ToString("d MMM yyyy", culture);
    }
}

/// <summary>
/// Message search over Microsoft Search (POST /search/query, entityTypes chatMessage). Results are paged with from/size;
/// the index lags new messages by a few minutes and cannot be filtered to one chat.
/// </summary>
public sealed partial class SearchViewModel : ObservableObject
{
    public const string LimitationsText =
        "Searches all your chats and channels via Microsoft Search. New messages can take a few minutes to appear, and results can't be limited to one chat.";

    private readonly GraphClient _graph;
    private readonly ISearchNavigator _navigator;
    private readonly ILogger _logger;
    private CancellationTokenSource? _cts;
    private string _activeQuery = string.Empty;
    private int _nextFrom;

    public SearchViewModel(GraphClient graph, ISearchNavigator navigator, ILogger logger)
    {
        _graph = graph;
        _navigator = navigator;
        _logger = logger;
    }

    public ObservableCollection<SearchResultViewModel> Results { get; } = [];

    public string Limitations => LimitationsText;

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadMoreCommand))]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    /// <summary>"12 results for “deploy”", "No results", or null before the first search.</summary>
    [ObservableProperty]
    public partial string? Summary { get; set; }

    partial void OnQueryChanged(string value) => _ = SearchDebouncedAsync(value);

    /// <summary>Runs the current query now (Enter).</summary>
    [RelayCommand]
    private Task Search() => RunAsync(Query, debounce: false);

    private bool CanLoadMore() => HasMore && !IsSearching;

    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private async Task LoadMore()
    {
        var ct = _cts?.Token ?? CancellationToken.None;
        await FetchAsync(_activeQuery, _nextFrom, append: true, ct);
    }

    [RelayCommand]
    private async Task Open(SearchResultViewModel? result)
    {
        if (result is null)
        {
            return;
        }

        Error = await _navigator.OpenSearchHitAsync(result.Hit);
        if (Error is null)
        {
            Opened?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Raised after a result was opened successfully (the shell closes the search panel).</summary>
    public event EventHandler? Opened;

    public void Cancel()
    {
        _cts?.Cancel();
    }

    private Task SearchDebouncedAsync(string query) => RunAsync(query, debounce: true);

    private async Task RunAsync(string query, bool debounce)
    {
        query = query.Trim();
        if (!debounce && query == _activeQuery && Results.Count > 0)
        {
            return;
        }

        if (_cts is not null)
        {
            await _cts.CancelAsync();
            _cts.Dispose();
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            if (debounce)
            {
                await Task.Delay(450, ct);
            }

            if (query.Length < 2)
            {
                _activeQuery = string.Empty;
                IsSearching = false;
                Results.Clear();
                HasMore = false;
                Summary = null;
                Error = null;
                return;
            }

            _activeQuery = query;
            await FetchAsync(query, 0, append: false, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task FetchAsync(string query, int from, bool append, CancellationToken ct)
    {
        IsSearching = true;
        Error = null;
        try
        {
            var page = await _graph.SearchMessagesAsync(query, from, GraphClient.SearchPageSize, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            if (!append)
            {
                Results.Clear();
            }

            var added = new List<SearchResultViewModel>();
            foreach (var hit in page.Hits)
            {
                if (Results.Any(r => r.Hit.MessageId == hit.MessageId && r.Hit.ChatId == hit.ChatId))
                {
                    continue;
                }

                var vm = new SearchResultViewModel(hit);
                Results.Add(vm);
                added.Add(vm);
            }

            _nextFrom = page.NextFrom;
            HasMore = page.MoreAvailable;
            Summary = Results.Count == 0
                ? $"No results for “{query}”"
                : page.MoreAvailable
                    ? $"{Results.Count} of about {page.Total} results for “{query}”"
                    : $"{Results.Count} result{(Results.Count == 1 ? string.Empty : "s")} for “{query}”";
            foreach (var vm in added)
            {
                vm.ConversationName = await _navigator.ResolveConversationNameAsync(vm.Hit);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (GraphServiceException ex)
        {
            _logger.LogInformation("Message search failed: {Status} {Code}", (int)ex.StatusCode, ex.Code);
            Error = ex.IsForbidden
                ? "Search was denied. Message search needs Chat.Read (or Chat.ReadWrite) and ChannelMessage.Read.All with admin consent."
                : ex.IsThrottled ? "Microsoft Search is throttling requests. Try again in a moment." : "Search failed: " + ex.Message;
        }
        catch (Exception ex) when (ex is HttpRequestException or AuthenticationRequiredException)
        {
            Error = "Search failed. Check your connection and sign-in.";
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
