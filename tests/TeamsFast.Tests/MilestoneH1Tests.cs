using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Core.Ui;
using TeamsFast.Graph;
using TeamsFast.Graph.Dto;
using TeamsFast.Graph.Http;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.Tests;

public class BottomPinTrackerTests
{
    [Fact]
    public void An_image_finishing_its_download_keeps_a_pinned_list_at_the_end()
    {
        var tracker = new BottomPinTracker();

        // The content grew by 150 px; the offset did not move, so the view is no longer at the end.
        var action = tracker.OnScroll(offset: 1000, scrollableHeight: 1150, verticalChange: 0, extentChange: 150, viewportChange: 0);

        Assert.Equal(PinAction.ScrollToEnd, action);
        Assert.True(tracker.IsPinned);
    }

    [Fact]
    public void Growth_without_user_input_never_unpins()
    {
        var tracker = new BottomPinTracker();

        // Several images load in a row, each more than the old 32 px tolerance.
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(PinAction.ScrollToEnd, tracker.OnScroll(1000 + (i * 200), 1200 + (i * 200), 0, 200, 0));
        }

        Assert.True(tracker.IsPinned);
        Assert.Equal(PinAction.ScrollToEnd, tracker.RequestEnd(fromMe: false));
    }

    [Fact]
    public void Viewport_resize_while_pinned_scrolls_back_to_the_end()
    {
        var tracker = new BottomPinTracker();
        Assert.Equal(PinAction.ScrollToEnd, tracker.OnScroll(800, 900, 0, 0, -100));
        Assert.True(tracker.IsPinned);
    }

    [Fact]
    public void A_list_that_is_at_the_end_needs_no_action()
    {
        var tracker = new BottomPinTracker();
        Assert.Equal(PinAction.None, tracker.OnScroll(1000, 1000, 40, 40, 0));
    }

    [Fact]
    public void Scrolling_up_unpins_and_incoming_messages_then_do_not_scroll()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();

        Assert.Equal(PinAction.None, tracker.OnScroll(offset: 400, scrollableHeight: 1000, verticalChange: -600, extentChange: 0, viewportChange: 0));
        tracker.ClearUserScrollIntent();

        Assert.False(tracker.IsPinned);
        Assert.Equal(PinAction.None, tracker.RequestEnd(fromMe: false));
    }

    [Fact]
    public void Content_growth_does_not_pin_a_list_the_user_scrolled_away_from()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();
        tracker.OnScroll(400, 1000, -600, 0, 0);
        tracker.ClearUserScrollIntent();

        Assert.Equal(PinAction.None, tracker.OnScroll(400, 1150, 0, 150, 0));
        Assert.False(tracker.IsPinned);
    }

    [Fact]
    public void My_own_message_pins_the_list_again_and_scrolls()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();
        tracker.OnScroll(400, 1000, -600, 0, 0);
        tracker.ClearUserScrollIntent();
        Assert.False(tracker.IsPinned);

        Assert.Equal(PinAction.ScrollToEnd, tracker.RequestEnd(fromMe: true));
        Assert.True(tracker.IsPinned);
    }

    [Fact]
    public void Scrolling_back_to_the_end_by_hand_pins_again()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();
        tracker.OnScroll(400, 1000, -600, 0, 0);
        tracker.ClearUserScrollIntent();

        tracker.OnUserScrollIntent();
        tracker.OnScroll(990, 1000, 590, 0, 0);
        tracker.ClearUserScrollIntent();

        Assert.True(tracker.IsPinned);
    }

    [Fact]
    public void A_wheel_tick_that_does_not_move_the_list_leaves_it_pinned()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();

        // No scroll event follows (already at the end); the intent is dropped.
        tracker.ClearUserScrollIntent();

        Assert.Equal(PinAction.ScrollToEnd, tracker.OnScroll(900, 1000, 0, 100, 0));
        Assert.True(tracker.IsPinned);
    }

    [Fact]
    public void A_stale_intent_does_not_unpin_on_a_later_virtualization_correction()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();
        tracker.ClearUserScrollIntent();

        // The offset moved because the extent estimate was corrected, not because the user scrolled.
        Assert.Equal(PinAction.ScrollToEnd, tracker.OnScroll(700, 1000, -50, 0, 0));
        Assert.True(tracker.IsPinned);
    }

    [Fact]
    public void Dragging_the_scrollbar_thumb_is_user_intent_until_released()
    {
        var tracker = new BottomPinTracker();
        tracker.SetDragging(true);
        tracker.OnScroll(300, 1000, -700, 0, 0);
        Assert.False(tracker.IsPinned);

        tracker.OnScroll(995, 1000, 695, 0, 0);
        Assert.True(tracker.IsPinned);

        tracker.SetDragging(false);
        Assert.Equal(PinAction.ScrollToEnd, tracker.OnScroll(995, 1100, 0, 100, 0));
    }

    [Fact]
    public void A_list_that_ends_up_at_the_bottom_on_its_own_pins_again()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();
        tracker.OnScroll(400, 1000, -600, 0, 0);
        tracker.ClearUserScrollIntent();

        // The window grew; the same offset is now the end of the list.
        Assert.Equal(PinAction.None, tracker.OnScroll(400, 410, 0, -590, 590));
        Assert.True(tracker.IsPinned);
    }

    [Fact]
    public void An_empty_history_page_cancels_the_anchor()
    {
        var tracker = new BottomPinTracker();
        tracker.BeginAnchor();
        Assert.True(tracker.IsAnchoring);

        Assert.False(tracker.EndAnchor(rowsAddedAbove: 0));
        Assert.False(tracker.IsAnchoring);
    }

    [Fact]
    public void A_history_page_restores_the_anchor_and_the_tracker_stays_quiet_meanwhile()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();
        tracker.OnScroll(30, 1000, -970, 0, 0);
        tracker.ClearUserScrollIntent();
        tracker.BeginAnchor();

        Assert.Equal(PinAction.None, tracker.OnScroll(30, 3000, 0, 2000, 0));
        Assert.Equal(PinAction.None, tracker.RequestEnd(fromMe: false));
        Assert.False(tracker.IsPinned);

        Assert.True(tracker.EndAnchor(rowsAddedAbove: 50));
        Assert.False(tracker.IsAnchoring);
    }

    [Fact]
    public void Switching_conversation_resets_everything()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();
        tracker.OnScroll(400, 1000, -600, 0, 0);
        tracker.BeginAnchor();
        tracker.SetDragging(true);

        tracker.Reset();

        Assert.True(tracker.IsPinned);
        Assert.False(tracker.IsAnchoring);
        Assert.Equal(PinAction.ScrollToEnd, tracker.OnScroll(900, 1000, 0, 100, 0));
        Assert.Equal(PinAction.ScrollToEnd, tracker.RequestEnd(fromMe: false));
    }

    [Fact]
    public void Jump_to_latest_pins_and_scrolls()
    {
        var tracker = new BottomPinTracker();
        tracker.OnUserScrollIntent();
        tracker.OnScroll(400, 1000, -600, 0, 0);
        tracker.ClearUserScrollIntent();

        Assert.Equal(PinAction.ScrollToEnd, tracker.JumpToLatest());
        Assert.True(tracker.IsPinned);
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void Chat_is_read_only_while_the_window_is_in_front_and_the_end_is_showing(bool foreground, bool pinned, bool unseen, bool expected)
    {
        Assert.Equal(expected, ReadMarkPolicy.ShouldMarkRead(foreground, pinned, unseen));
    }
}

public class ReactionTests
{
    private const string Me = "11111111-aaaa";

    private static MessageReaction R(string type, string? user, string? name = null) => new(type, user, name, DateTimeOffset.UnixEpoch);

    [Fact]
    public void Variation_selectors_do_not_make_a_different_reaction()
    {
        Assert.Equal("❤", ReactionKeys.Normalize("❤️"));
        Assert.True(ReactionKeys.Same("❤️", "❤"));
        Assert.False(ReactionKeys.Same("👍", "❤"));
    }

    [Fact]
    public void Chips_group_by_normalized_emoji_and_mark_mine_with_any_id_casing()
    {
        var chips = ReactionSummary.Build([R("❤️", "u2"), R("❤", Me.ToUpperInvariant()), R("👍", "u3")], Me, null);

        var heart = Assert.Single(chips, c => c.Key == "❤");
        Assert.Equal(2, heart.Count);
        Assert.True(heart.IsMine);
        Assert.Equal("❤️", heart.ReactionType);
        Assert.False(chips.Single(c => c.Key == "👍").IsMine);
    }

    [Fact]
    public void Names_come_from_the_directory_and_mine_is_you()
    {
        var people = new PeopleDirectory();
        people.Add("U2", "Lan");
        var chips = ReactionSummary.Build([R("👍", "u2"), R("👍", Me, "Preview User"), R("👍", "u9"), R("👍", "u8", "  Graph Name ")], Me, people);

        Assert.Equal(["Lan", "You", "Unknown user", "Graph Name"], chips.Single().Names);
        Assert.Equal("👍 Lan\n👍 You\n👍 Unknown user\n👍 Graph Name", chips.Single().Tooltip);
        Assert.Equal("👍 4, reacted by Lan, You, Unknown user, Graph Name", chips.Single().AccessibleName);
    }

    [Fact]
    public void The_same_person_reacting_twice_counts_once()
    {
        var chips = ReactionSummary.Build([R("👍", Me), R("👍", Me.ToUpperInvariant())], Me, null);
        Assert.Equal(1, chips.Single().Count);
        Assert.Equal(["You"], chips.Single().Names);
    }

    [Fact]
    public void Custom_reactions_show_their_name_and_cannot_be_toggled()
    {
        var custom = new MessageReaction(ReactionKeys.CustomType, "u2", null, null, "party-parrot", "https://example.invalid/p.gif");
        var chip = ReactionSummary.Build([custom, custom with { UserId = "u3" }], Me, null).Single();

        Assert.True(chip.IsCustom);
        Assert.Equal("party-parrot", chip.Emoji);
        Assert.Equal(string.Empty, chip.ReactionType);
        Assert.Equal(2, chip.Count);
    }

    [Fact]
    public void Unresolved_ids_skip_me_known_people_and_reactions_that_carry_a_name()
    {
        var people = new PeopleDirectory();
        people.Add("u2", "Lan");
        var ids = ReactionSummary.UnresolvedUserIds([R("👍", Me), R("👍", "u2"), R("👍", "u3"), R("😆", "U3"), R("😆", "u4", "Named")], Me, people);
        Assert.Equal(["u3"], ids);
    }

    [Fact]
    public void Toggling_adds_my_reaction_and_a_second_toggle_removes_it_again()
    {
        IReadOnlyList<MessageReaction> reactions = [R("👍", "u2")];

        var added = ReactionKeys.Toggle(reactions, "👍", Me, "Me", DateTimeOffset.UnixEpoch, out var mine);
        Assert.True(mine);
        Assert.Equal(2, added.Count);
        Assert.True(ReactionKeys.IsMine(added, "👍", Me));

        var removed = ReactionKeys.Toggle(added, "👍", Me, "Me", DateTimeOffset.UnixEpoch, out mine);
        Assert.False(mine);
        Assert.Equal(["u2"], removed.Select(r => r.UserId));
    }

    [Fact]
    public void Toggling_matches_the_emoji_with_or_without_variation_selector_and_leaves_custom_reactions_alone()
    {
        var custom = new MessageReaction(ReactionKeys.CustomType, Me, null, null, "party", null);
        IReadOnlyList<MessageReaction> reactions = [R("❤", Me), custom];

        Assert.True(ReactionKeys.IsMine(reactions, "❤️", Me));
        var removed = ReactionKeys.Toggle(reactions, "❤️", Me, "Me", DateTimeOffset.UnixEpoch, out var mine);

        Assert.False(mine);
        Assert.Equal([custom], removed);
    }

    [Fact]
    public void People_directory_matches_ids_case_insensitively_and_ignores_blanks()
    {
        var people = new PeopleDirectory();
        Assert.True(people.Add("ABC", " Lan "));
        Assert.False(people.Add("abc", "Other"));
        Assert.False(people.Add(null, "x"));
        Assert.False(people.Add("id", "  "));
        Assert.True(people.AddRange([new ChatMember("u2", "Minh", null), new ChatMember(null, "No id", null)]));

        Assert.True(people.TryGetName("abc", out var name));
        Assert.Equal("Lan", name);
        Assert.True(people.TryGetName("U2", out name));
        Assert.Equal("Minh", name);
        Assert.False(people.TryGetName("zzz", out _));
        Assert.Equal(2, people.Count);
        Assert.True(people.Add("abc", "Lan B", overwrite: true));
    }
}

public class ReactionMappingTests
{
    [Fact]
    public void Graph_reactions_keep_the_user_id_and_map_legacy_names()
    {
        var m = GraphMapper.ToMessage(new GraphChatMessage
        {
            Id = "1",
            MessageType = "message",
            Reactions =
            [
                new() { ReactionType = "like", User = new() { User = new() { Id = "u1" } } },
                new() { ReactionType = "heart", User = new() { User = new() { Id = "u2", DisplayName = "Lan" } } },
            ],
        }, "c");

        Assert.Equal(("👍", "u1", (string?)null), (m.Reactions[0].ReactionType, m.Reactions[0].UserId, m.Reactions[0].DisplayName));
        Assert.Equal("Lan", m.Reactions[1].DisplayName);
        Assert.True(ReactionKeys.Same(m.Reactions[1].ReactionType, "❤"));
    }

    [Fact]
    public void Custom_reactions_keep_their_name_and_image()
    {
        var m = GraphMapper.ToMessage(new GraphChatMessage
        {
            Id = "1",
            MessageType = "message",
            Reactions = [new() { ReactionType = "custom", DisplayName = "party-parrot", ReactionContentUrl = "https://example.invalid/p.gif", User = new() { User = new() { Id = "u1" } } }],
        }, "c");

        var r = Assert.Single(m.Reactions);
        Assert.Equal(("custom", "party-parrot", "https://example.invalid/p.gif"), (r.ReactionType, r.ReactionName, r.ContentUrl));
        Assert.True(ReactionKeys.IsCustom(r));
    }

    [Fact]
    public void The_read_marker_never_moves_back()
    {
        var existing = new ChatSummary { Id = "c1", LastReadAt = DateTimeOffset.Parse("2026-01-01T10:00:00Z", CultureInfo.InvariantCulture) };
        var stale = new GraphChat { Id = "c1", ChatType = "oneOnOne", Viewpoint = new() { LastMessageReadDateTime = DateTimeOffset.Parse("2026-01-01T09:00:00Z", CultureInfo.InvariantCulture) } };
        var newer = new GraphChat { Id = "c1", ChatType = "oneOnOne", Viewpoint = new() { LastMessageReadDateTime = DateTimeOffset.Parse("2026-01-01T11:00:00Z", CultureInfo.InvariantCulture) } };

        Assert.Equal(existing.LastReadAt, GraphMapper.ToChat(stale, existing).LastReadAt);
        Assert.Equal(newer.Viewpoint!.LastMessageReadDateTime, GraphMapper.ToChat(newer, existing).LastReadAt);
        Assert.Equal(stale.Viewpoint!.LastMessageReadDateTime, GraphMapper.ToChat(stale, null).LastReadAt);
    }

    [Fact]
    public void An_older_preview_from_the_chat_list_does_not_move_the_summary_back()
    {
        var existing = new ChatSummary
        {
            Id = "c1",
            LastMessageId = "new",
            LastMessageAt = DateTimeOffset.Parse("2026-01-01T10:00:00Z", CultureInfo.InvariantCulture),
            LastMessagePreview = "newest",
        };
        var lagging = new GraphChat
        {
            Id = "c1",
            ChatType = "oneOnOne",
            LastMessagePreview = new() { Id = "old", CreatedDateTime = DateTimeOffset.Parse("2026-01-01T09:00:00Z", CultureInfo.InvariantCulture), Body = new() { ContentType = "text", Content = "older" } },
        };

        var mapped = GraphMapper.ToChat(lagging, existing);

        Assert.Equal(("new", "newest"), (mapped.LastMessageId, mapped.LastMessagePreview));
        Assert.Equal(existing.LastMessageAt, mapped.LastMessageAt);
    }

    [Fact]
    public async Task User_names_are_looked_up_once_and_misses_are_remembered()
    {
        var stub = new StubHandler((req, _) => req.RequestUri!.AbsolutePath.EndsWith("/users/u9", StringComparison.Ordinal)
            ? StubHandler.Json("""{"id":"u9","displayName":" Minh Trần "}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = new GraphClient(new HttpClient(new GraphAuthHandler(new FakeTokens()) { InnerHandler = new GraphRetryHandler(new RetryPolicy { MaxAttempts = 1 }, NullLogger.Instance) { InnerHandler = stub } }) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance);
        var resolver = new UserNameResolver(client);
        var people = new PeopleDirectory();

        Assert.True(await resolver.ResolveAsync(["u9", "u8", "U9"], people, CancellationToken.None));
        Assert.False(await resolver.ResolveAsync(["u9", "u8"], people, CancellationToken.None));

        Assert.True(people.TryGetName("u9", out var name));
        Assert.Equal("Minh Trần", name);
        Assert.False(people.TryGetName("u8", out _));
        Assert.Equal(2, stub.Requests.Count); // one request per id, ever
        Assert.Contains("$select=id,displayName", stub.Requests[0].Uri.Query, StringComparison.Ordinal);
    }
}

public sealed class ReactionSyncTests : IAsyncLifetime
{
    private const string MyId = "me";
    private readonly AesGcmCacheProtector _protector = new(AesGcmCacheProtector.GenerateKey());
    private CacheDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = new CacheDatabase(null, _protector);
        await _db.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        _protector.Dispose();
    }

    private SyncEngine CreateEngine(Func<HttpRequestMessage, int, HttpResponseMessage> respond, out StubHandler stub)
    {
        stub = new StubHandler(respond);
        var retry = new GraphRetryHandler(new RetryPolicy { MaxAttempts = 1 }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = retry };
        var graph = new GraphClient(new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance);
        return new SyncEngine(graph, _db, new SyncIdentity(MyId, "Me", "tid"), new SyncOptions(), NullLogger<SyncEngine>.Instance);
    }

    private static ChatMessageItem Msg(string id, int minute, string from = "u2", params MessageReaction[] reactions) => new()
    {
        Id = id,
        ChatId = "c1",
        CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(minute),
        LastModifiedAt = DateTimeOffset.UnixEpoch.AddMinutes(minute),
        FromUserId = from,
        FromDisplayName = from == MyId ? "Me" : "Lan",
        BodyContent = "<p>hello " + id + "</p>",
        Reactions = reactions,
    };

    private static string MsgJson(string id, string created, string body, string from = "u2") =>
        "{\"id\":\"" + id + "\",\"messageType\":\"message\",\"createdDateTime\":\"" + created + "\",\"lastModifiedDateTime\":\"" + created
        + "\",\"body\":{\"contentType\":\"html\",\"content\":\"" + body + "\"},\"from\":{\"user\":{\"id\":\"" + from + "\",\"displayName\":\"Lan\"}}}";

    [Fact]
    public async Task A_reaction_is_stored_and_shown_before_the_request_is_sent()
    {
        var message = Msg("m1", 1);
        await _db.UpsertMessagesAsync([message]);
        var engine = CreateEngine((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent), out var stub);
        var seen = new List<(int RequestsSoFar, int Reactions)>();
        engine.MessagesUpdated += (_, u) => seen.Add((stub.Requests.Count, u.Upserted.Single().Reactions.Count));

        await engine.ToggleReactionAsync(message, "👍");

        Assert.Equal((0, 1), seen[0]); // shown before any request went out
        Assert.EndsWith("/setReaction", stub.Requests.Single().Uri.AbsolutePath, StringComparison.Ordinal);
        var stored = Assert.Single(await _db.LoadMessagesAsync("c1", 10));
        Assert.Equal(MyId, Assert.Single(stored.Reactions).UserId);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task A_failed_reaction_request_restores_the_previous_reactions()
    {
        var message = Msg("m1", 1, "u2", new MessageReaction("👍", "u2", null, null));
        await _db.UpsertMessagesAsync([message]);
        var engine = CreateEngine((_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden), out _);
        var updates = new List<ChatMessageItem>();
        engine.MessagesUpdated += (_, u) => updates.Add(u.Upserted.Single());

        await Assert.ThrowsAsync<GraphServiceException>(() => engine.ToggleReactionAsync(message, "❤️"));

        Assert.Equal([2, 1], updates.Select(u => u.Reactions.Count)); // optimistic, then rolled back
        var stored = Assert.Single(await _db.LoadMessagesAsync("c1", 10));
        Assert.Equal(["u2"], stored.Reactions.Select(r => r.UserId));
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task A_second_click_while_the_first_is_in_flight_is_ignored()
    {
        var message = Msg("m1", 1);
        await _db.UpsertMessagesAsync([message]);
        using var release = new ManualResetEventSlim();
        var engine = CreateEngine((_, _) =>
        {
            release.Wait(TimeSpan.FromSeconds(10));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }, out var stub);

        var first = Task.Run(() => engine.ToggleReactionAsync(message, "👍"));
        await Task.Delay(300);
        await engine.ToggleReactionAsync(message, "👍"); // double click: returns at once, sends nothing
        release.Set();
        await first;

        Assert.Single(stub.Requests);
        var stored = Assert.Single(await _db.LoadMessagesAsync("c1", 10));
        Assert.Single(stored.Reactions);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task Marking_read_uses_the_newest_cached_message_when_the_chat_list_is_stale()
    {
        // The chat list still shows an old message as the last one (and the chat as read); the open chat already synced a newer one.
        await _db.UpsertChatsAsync([new ChatSummary
        {
            Id = "c1",
            Kind = ChatKind.OneOnOne,
            LastMessageId = "m1",
            LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(1),
            LastMessageFromId = "u2",
            LastReadAt = DateTimeOffset.UnixEpoch.AddMinutes(1),
        }]);
        await _db.UpsertMessagesAsync([Msg("m1", 1), Msg("m2", 5)]);
        var engine = CreateEngine((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent), out var stub);
        await engine.LoadCacheAsync();

        await engine.MarkReadAsync("c1");

        Assert.EndsWith("/markChatReadForUser", Assert.Single(stub.Requests).Uri.AbsolutePath, StringComparison.Ordinal);
        var chat = engine.GetChat("c1")!;
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(5), chat.LastReadAt);
        Assert.Equal("m2", chat.LastMessageId);
        Assert.False(chat.IsUnread(MyId));
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task Marking_read_does_nothing_when_the_newest_message_is_mine()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(1), LastMessageFromId = "u2", LastReadAt = DateTimeOffset.UnixEpoch.AddMinutes(1) }]);
        await _db.UpsertMessagesAsync([Msg("m1", 1), Msg("m2", 5, MyId)]);
        var engine = CreateEngine((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent), out var stub);
        await engine.LoadCacheAsync();

        await engine.MarkReadAsync("c1");

        Assert.Empty(stub.Requests);
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task The_open_chats_message_sync_updates_the_chat_summary_at_once()
    {
        await _db.UpsertChatsAsync([new ChatSummary
        {
            Id = "c1",
            Kind = ChatKind.OneOnOne,
            LastMessageId = "m1",
            LastMessageAt = DateTimeOffset.Parse("2025-01-01T00:01:00Z", CultureInfo.InvariantCulture),
            LastMessagePreview = "one",
            LastMessageFromId = "u2",
            LastReadAt = DateTimeOffset.Parse("2025-01-01T00:01:00Z", CultureInfo.InvariantCulture),
        }]);
        var engine = CreateEngine((_, _) => StubHandler.Json($$"""{"value":[{{MsgJson("m2", "2025-01-01T00:03:00Z", "<p>fresh news</p>")}}]}"""), out _);
        await engine.LoadCacheAsync();
        var chatUpdates = new List<IReadOnlyList<ChatSummary>>();
        engine.ChatsUpdated += (_, c) => chatUpdates.Add(c);

        await engine.SyncChatMessagesAsync("c1", CancellationToken.None);

        var chat = engine.GetChat("c1")!;
        Assert.Equal(("m2", "fresh news", "u2", "Lan"), (chat.LastMessageId, chat.LastMessagePreview, chat.LastMessageFromId, chat.LastMessageFromName));
        Assert.Equal(DateTimeOffset.Parse("2025-01-01T00:03:00Z", CultureInfo.InvariantCulture), chat.LastMessageAt);
        Assert.NotEmpty(chatUpdates);
        Assert.True(chat.IsUnread(MyId));
        await engine.DisposeAsync();
    }

    [Fact]
    public async Task An_older_message_from_the_sync_does_not_change_the_summary()
    {
        await _db.UpsertChatsAsync([new ChatSummary { Id = "c1", LastMessageId = "m9", LastMessageAt = DateTimeOffset.Parse("2025-01-02T00:00:00Z", CultureInfo.InvariantCulture) }]);
        var engine = CreateEngine((_, _) => StubHandler.Json($$"""{"value":[{{MsgJson("m2", "2025-01-01T00:03:00Z", "<p>old</p>")}}]}"""), out _);
        await engine.LoadCacheAsync();

        await engine.SyncChatMessagesAsync("c1", CancellationToken.None);

        Assert.Equal("m9", engine.GetChat("c1")!.LastMessageId);
        await engine.DisposeAsync();
    }
}

public class ChannelReactionTests : IAsyncLifetime
{
    private const string Me = "me-id";
    private readonly AesGcmCacheProtector _protector = new(AesGcmCacheProtector.GenerateKey());
    private CacheDatabase _db = null!;
    private ChannelService _service = null!;
    private Func<HttpRequestMessage, int, HttpResponseMessage> _respond = (_, _) => new HttpResponseMessage(HttpStatusCode.NoContent);
    private StubHandler _stub = null!;
    private readonly List<MessagesUpdate> _updates = [];

    public async Task InitializeAsync()
    {
        _db = new CacheDatabase(null, _protector);
        await _db.InitializeAsync();
        _stub = new StubHandler((r, n) => _respond(r, n));
        var http = GraphClient.CreateHttpClient(new FakeTokens(), NullLogger.Instance, null, _stub);
        _service = new ChannelService(new GraphClient(http, NullLogger<GraphClient>.Instance), _db, new SyncIdentity(Me, "Me", "tenant"),
            new ChannelSyncOptions(), NullLogger<ChannelService>.Instance);
        _service.MessagesUpdated += (_, u) => { lock (_updates) { _updates.Add(u); } };
    }

    public async Task DisposeAsync()
    {
        await _service.DisposeAsync();
        await _db.DisposeAsync();
        _protector.Dispose();
    }

    private static ChatMessageItem Post(params MessageReaction[] reactions) => new()
    {
        Id = "p1",
        ChatId = ConversationKey.ChannelPosts("t", "c"),
        CreatedAt = DateTimeOffset.UnixEpoch,
        LastModifiedAt = DateTimeOffset.UnixEpoch,
        Reactions = reactions,
    };

    [Fact]
    public void The_change_signature_notices_a_swapped_emoji_or_person_not_only_the_count()
    {
        var a = Post(new MessageReaction("👍", "u1", null, null));
        var otherEmoji = Post(new MessageReaction("❤️", "u1", null, null));
        var otherPerson = Post(new MessageReaction("👍", "u2", null, null));

        Assert.NotEqual(ChannelService.Signature(a), ChannelService.Signature(otherEmoji));
        Assert.NotEqual(ChannelService.Signature(a), ChannelService.Signature(otherPerson));
        Assert.Equal(ChannelService.Signature(a), ChannelService.Signature(Post(new MessageReaction("👍", "U1", "Name", DateTimeOffset.UnixEpoch))));
    }

    [Fact]
    public void The_change_signature_does_not_depend_on_reaction_order()
    {
        var one = Post(new MessageReaction("👍", "u1", null, null), new MessageReaction("❤️", "u2", null, null));
        var two = Post(new MessageReaction("❤", "u2", null, null), new MessageReaction("👍", "u1", null, null));
        Assert.Equal(ChannelService.Signature(one), ChannelService.Signature(two));
    }

    [Fact]
    public async Task A_channel_reaction_is_shown_first_and_rolled_back_when_the_request_fails()
    {
        var post = Post();
        var requestsAtFirstUpdate = -1;
        _service.MessagesUpdated += (_, _) =>
        {
            if (requestsAtFirstUpdate < 0)
            {
                requestsAtFirstUpdate = _stub.Requests.Count;
            }
        };
        _respond = (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden);

        await Assert.ThrowsAsync<GraphServiceException>(() => _service.ToggleReactionAsync(post, "👍"));

        Assert.Equal(0, requestsAtFirstUpdate);
        Assert.Equal([1, 0], _updates.Select(u => u.Upserted.Single().Reactions.Count));
    }
}
