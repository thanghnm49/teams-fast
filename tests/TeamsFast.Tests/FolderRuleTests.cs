using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;
using TeamsFast.Storage;
using TeamsFast.Sync;

namespace TeamsFast.Tests;

/// <summary>Milestone G2: folder auto-assign rules.</summary>
public sealed class FolderRuleResolverTests
{
    private static readonly ChatMember Me = new("me", "Me", null);
    private static readonly ChatMember Lan = new("lan-id", "Nguyễn Thị Lan", null);
    private static readonly ChatMember Bao = new("bao-id", "Võ Quốc Bảo", null);

    private static ChatSummary Chat(string id, ChatKind kind, string? topic, params ChatMember[] others) =>
        new() { Id = id, Kind = kind, Topic = topic, Members = [Me, .. others] };

    private static ChatFolder Folder(string id, int order, params FolderRule[] rules) =>
        new(id, id, order, false) { Rules = FolderRuleSet.Create(rules) };

    private static string? Resolve(ChatSummary chat, params ChatFolder[] folders) => FolderRuleResolver.Create(folders, "me")?.Resolve(chat);

    [Theory]
    [InlineData("VF.Phê duyệt thanh toán", "phe duyet")]
    [InlineData("VF.Phê duyệt thanh toán", "PHÊ DUYỆT")]
    [InlineData("LTH. VẬN HÀNH HỆ THỐNG", "van hanh")]
    [InlineData("Đội Đà Nẵng", "doi da nang")]
    [InlineData("IMP.Hỗ trợ IT hệ thống", "imp.")]
    [InlineData("Dự   án  Q4", "du an q4")]
    public void Title_matching_ignores_case_diacritics_and_spacing(string topic, string text) =>
        Assert.Equal("f", Resolve(Chat("c", ChatKind.Group, topic), Folder("f", 1, new FolderRule { TitleContains = text })));

    [Fact]
    public void Title_matching_is_still_a_substring_match()
    {
        Assert.Null(Resolve(Chat("c", ChatKind.Group, "IMP. DEV"), Folder("f", 1, new FolderRule { TitleContains = "LTH" })));
        Assert.Equal("f", Resolve(Chat("c", ChatKind.OneOnOne, null, Lan), Folder("f", 1, new FolderRule { TitleContains = "thi lan" })));
    }

    [Fact]
    public void Kind_and_member_rules()
    {
        var meetings = Folder("meetings", 1, new FolderRule { Kind = ChatKind.Meeting });
        var lan = Folder("lan", 2, new FolderRule { MemberId = "LAN-ID", MemberName = "Lan" });

        Assert.Equal("meetings", Resolve(Chat("m", ChatKind.Meeting, "Standup"), meetings, lan));
        Assert.Equal("lan", Resolve(Chat("g", ChatKind.Group, "x", Lan, Bao), meetings, lan));
        Assert.Null(Resolve(Chat("o", ChatKind.OneOnOne, null, Bao), meetings, lan));
    }

    [Fact]
    public void Fields_of_a_rule_are_ANDed_and_rules_of_a_folder_ORed()
    {
        var folder = Folder("f", 1,
            new FolderRule { Kind = ChatKind.Group, TitleContains = "imp" },
            new FolderRule { Kind = ChatKind.OneOnOne, MemberId = "bao-id" });

        Assert.Equal("f", Resolve(Chat("1", ChatKind.Group, "IMP. UAT"), folder));
        Assert.Null(Resolve(Chat("2", ChatKind.Meeting, "IMP. UAT"), folder));
        Assert.Equal("f", Resolve(Chat("3", ChatKind.OneOnOne, null, Bao), folder));
        Assert.Null(Resolve(Chat("4", ChatKind.Group, "other", Bao), folder));
    }

    [Fact]
    public void The_first_matching_folder_in_sidebar_order_wins()
    {
        var later = Folder("later", 5, new FolderRule { TitleContains = "imp" });
        var earlier = Folder("earlier", 2, new FolderRule { Kind = ChatKind.Group });
        Assert.Equal("earlier", Resolve(Chat("c", ChatKind.Group, "IMP"), later, earlier));
    }

    [Fact]
    public void Empty_rules_are_dropped_and_no_rules_means_no_resolver()
    {
        Assert.Null(FolderRuleSet.Create([new FolderRule(), new FolderRule { TitleContains = "   " }, new FolderRule { Kind = ChatKind.Unknown }]));
        Assert.Null(FolderRuleResolver.Create([Folder("f", 1)], "me"));
        var set = FolderRuleSet.Create([new FolderRule { TitleContains = "  a  " }, new FolderRule { TitleContains = "a" }])!;
        Assert.Equal("a", Assert.Single(set.Items).TitleContains);
    }

    [Fact]
    public void Rule_sets_compare_by_value()
    {
        var a = FolderRuleSet.Create([new FolderRule { Kind = ChatKind.Meeting }]);
        var b = FolderRuleSet.Create([new FolderRule { Kind = ChatKind.Meeting }]);
        Assert.Equal(a, b);
        Assert.Equal(new ChatFolder("f", "F", 1, false) { Rules = a }, new ChatFolder("f", "F", 1, false) { Rules = b });
        Assert.Equal("Meeting chats · title contains “x” · with Lan", new FolderRule { Kind = ChatKind.Meeting, TitleContains = "x", MemberId = "l", MemberName = "Lan" }.Describe());
    }

    [Fact]
    public void Sidebar_shows_rule_filed_chats_in_their_folder_and_lists_the_rules()
    {
        var rules = FolderRuleSet.Create([new FolderRule { Kind = ChatKind.Meeting }]);
        var folders = new[] { new ChatFolder(ChatFolder.FavoritesId, ChatFolder.FavoritesName, 0, false), new ChatFolder("m", "Meetings", 1, false) { Rules = rules } };
        var chats = new[] { new ChatSummary { Id = "a", AutoFolderId = "m" }, new ChatSummary { Id = "b" } };

        var rows = ChatSidebarLayout.Build(chats, folders, "me");

        var header = rows.OfType<SidebarHeaderEntry>().Single(h => h.FolderId == "m");
        Assert.Equal(1, header.ChatCount);
        Assert.Contains("Meeting chats", header.RulesSummary, StringComparison.Ordinal);
        Assert.Equal("m", rows.OfType<SidebarChatEntry>().Single(c => c.Chat.Id == "a").SectionKey);
    }

    [Fact]
    public void Rules_merge_last_writer_wins_and_round_trip_through_the_file()
    {
        var t0 = DateTimeOffset.UnixEpoch.AddDays(20000);
        var baseLayout = FolderLayout.Empty.WithFolder(new ChatFolder("f", "F", 1, false), t0);
        var a = baseLayout.WithFolder(new ChatFolder("f", "F", 1, false) { Rules = FolderRuleSet.Create([new FolderRule { Kind = ChatKind.Meeting }]) }, t0.AddMinutes(1));
        var b = baseLayout.WithFolder(new ChatFolder("f", "F", 1, true), t0.AddMinutes(2));

        var merged = FolderLayout.Merge(a, b);
        var back = FolderLayout.Deserialize(merged.Serialize())!;

        var f = back.LiveFolders().Single(x => x.Id == "f");
        Assert.True(f.IsCollapsed);
        Assert.Equal(ChatKind.Meeting, Assert.Single(f.Rules!.Items).Kind);
        Assert.Contains("\"kind\":\"Meeting\"", System.Text.Encoding.UTF8.GetString(merged.Serialize()), StringComparison.Ordinal);
    }
}

/// <summary>Rules inside the engine: manual placement wins, persistence, and the cache.</summary>
public sealed class FolderRuleEngineTests : IAsyncLifetime
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("teamsfast-rules");
    private readonly AesGcmCacheProtector _protector = new(AesGcmCacheProtector.GenerateKey());
    private CacheDatabase _db = null!;
    private SyncEngine _engine = null!;

    private string DbPath => Path.Combine(_dir.FullName, "cache.db");

    public async Task InitializeAsync()
    {
        _db = new CacheDatabase(DbPath, _protector);
        await _db.InitializeAsync();
        await _db.UpsertChatsAsync([
            new ChatSummary { Id = "m1", Kind = ChatKind.Meeting, Topic = "Weekly sync", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(4) },
            new ChatSummary { Id = "g1", Kind = ChatKind.Group, Topic = "IMP. Hỗ trợ IT", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(3) },
            new ChatSummary { Id = "g2", Kind = ChatKind.Group, Topic = "LTH. Vận hành", LastMessageAt = DateTimeOffset.UnixEpoch.AddMinutes(2) },
        ]);
        _engine = await StartEngineAsync();
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        await _db.DisposeAsync();
        _protector.Dispose();
        CacheDatabase.DeleteAccountData(_dir.FullName);
    }

    [Fact]
    public async Task Rules_file_unplaced_chats_and_manual_placement_wins()
    {
        var imp = await _engine.CreateFolderAsync("IMP");
        var other = await _engine.CreateFolderAsync("Other");
        await _engine.SetFolderRulesAsync(imp.Id, FolderRuleSet.Create([new FolderRule { TitleContains = "imp" }, new FolderRule { Kind = ChatKind.Meeting }]));

        Assert.Equal(imp.Id, _engine.GetChat("g1")!.EffectiveFolderId);
        Assert.Equal(imp.Id, _engine.GetChat("m1")!.EffectiveFolderId);
        Assert.Null(_engine.GetChat("g2")!.EffectiveFolderId);
        Assert.Null(_engine.GetChat("g1")!.FolderId); // auto-filed, not stored as an assignment

        await _engine.MoveChatToFolderAsync("m1", other.Id);
        Assert.Equal(other.Id, _engine.GetChat("m1")!.EffectiveFolderId);

        // "Remove from folder" on an auto-filed chat keeps it in Recent from then on.
        await _engine.MoveChatToFolderAsync("g1", null);
        Assert.Null(_engine.GetChat("g1")!.EffectiveFolderId);
        Assert.True(_engine.IsManuallyPlaced("g1"));
        Assert.DoesNotContain("g1", (await _db.LoadChatFoldersAsync()).Keys);
    }

    [Fact]
    public async Task Deleting_the_folder_a_chat_was_placed_in_hands_it_back_to_the_rules()
    {
        var manual = await _engine.CreateFolderAsync("Manual");
        var auto = await _engine.CreateFolderAsync("Auto");
        await _engine.MoveChatToFolderAsync("g2", manual.Id);
        await _engine.SetFolderRulesAsync(auto.Id, FolderRuleSet.Create([new FolderRule { Kind = ChatKind.Group }]));
        Assert.Equal(manual.Id, _engine.GetChat("g2")!.EffectiveFolderId);

        await _engine.DeleteFolderAsync(manual.Id);

        Assert.Equal(auto.Id, _engine.GetChat("g2")!.EffectiveFolderId);
        Assert.False(_engine.IsManuallyPlaced("g2"));
    }

    [Fact]
    public async Task Changing_rules_raises_chat_updates_and_survives_a_restart_encrypted()
    {
        var f = await _engine.CreateFolderAsync("Vận hành");
        IReadOnlyList<ChatSummary>? updated = null;
        _engine.ChatsUpdated += (_, chats) => updated = chats;
        await _engine.SetFolderRulesAsync(f.Id, FolderRuleSet.Create([new FolderRule { TitleContains = "SECRET-RULE-van hanh", MemberId = "x", MemberName = "SECRET-PERSON" }]));
        Assert.NotNull(updated);

        await _engine.SetFolderRulesAsync(f.Id, FolderRuleSet.Create([new FolderRule { TitleContains = "van hanh" }, new FolderRule { MemberId = "x", MemberName = "SECRET-PERSON" }]));
        await _engine.DisposeAsync();
        _engine = await StartEngineAsync();

        var reloaded = _engine.Folders.Single(x => x.Id == f.Id);
        Assert.Equal(2, reloaded.Rules!.Items.Count);
        Assert.Equal(f.Id, _engine.GetChat("g2")!.EffectiveFolderId);

        await _db.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var raw = await File.ReadAllBytesAsync(DbPath);
        var wal = File.Exists(DbPath + "-wal") ? await File.ReadAllBytesAsync(DbPath + "-wal") : [];
        foreach (var bytes in new[] { raw, wal })
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain("SECRET-PERSON", text, StringComparison.Ordinal);
            Assert.DoesNotContain("van hanh", text, StringComparison.Ordinal);
        }

        _db = new CacheDatabase(DbPath, _protector);
        await _db.InitializeAsync();
    }

    [Fact]
    public async Task Clearing_rules_returns_chats_to_Recent()
    {
        var f = await _engine.CreateFolderAsync("All groups");
        await _engine.SetFolderRulesAsync(f.Id, FolderRuleSet.Create([new FolderRule { Kind = ChatKind.Group }]));
        Assert.Equal(f.Id, _engine.GetChat("g2")!.EffectiveFolderId);

        await _engine.SetFolderRulesAsync(f.Id, null);

        Assert.Null(_engine.GetChat("g2")!.EffectiveFolderId);
        Assert.Null(_engine.Folders.Single(x => x.Id == f.Id).Rules);
    }

    private async Task<SyncEngine> StartEngineAsync()
    {
        var stub = new StubHandler((_, _) => StubHandler.Json("{\"value\":[]}"));
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = stub };
        var graph = new GraphClient(new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) }, NullLogger<GraphClient>.Instance);
        var engine = new SyncEngine(graph, _db, new SyncIdentity("me", "Me", "tid"), new SyncOptions(), NullLogger<SyncEngine>.Instance);
        await engine.LoadCacheAsync();
        return engine;
    }
}
