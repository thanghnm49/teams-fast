using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Html;
using TeamsFast.Graph;
using TeamsFast.Graph.Http;

namespace TeamsFast.Tests;

public class AttachmentTests
{
    private const string UploadUrl = "https://contoso-my.sharepoint.com/personal/x/_api/v2.0/drive/uploadSession?guid=1&tempauth=secret";

    private static readonly string DriveItemJson = """
        {"id":"item-1","name":"report (1).pdf","eTag":"\"{153FA47D-18C9-4179-BE08-9879815A9F90},2\"",
         "webUrl":"https://contoso-my.sharepoint.com/personal/me/Documents/Microsoft%20Teams%20Chat%20Files/report%20(1).pdf",
         "parentReference":{"driveId":"drive-1"}}
        """;

    private static (GraphClient Client, StubHandler Stub, List<HttpRequestMessage> Raw) Create(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var raw = new List<HttpRequestMessage>();
        var stub = new StubHandler((req, n) =>
        {
            raw.Add(req);
            return respond(req, n);
        });
        var retry = new GraphRetryHandler(new RetryPolicy { BaseDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5), MaxAttempts = 1 }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = retry };
        var http = new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) };
        var client = new GraphClient(http, NullLogger<GraphClient>.Instance) { ChunkSize = 4, ChunkRetryDelay = TimeSpan.Zero };
        return (client, stub, raw);
    }

    [Fact]
    public async Task Small_file_uses_single_put_into_teams_chat_files_with_rename()
    {
        var (client, stub, raw) = Create((_, _) => StubHandler.Json(DriveItemJson, HttpStatusCode.Created));
        var bytes = Encoding.UTF8.GetBytes("hello");
        long reported = 0;
        var item = await client.UploadChatFileAsync("report.pdf", new MemoryStream(bytes), bytes.Length, new SyncProgress(v => reported = v), CancellationToken.None);

        var req = Assert.Single(stub.Requests);
        Assert.Equal(HttpMethod.Put, req.Method);
        Assert.Equal("/v1.0/me/drive/root:/Microsoft%20Teams%20Chat%20Files/report.pdf:/content", req.Uri.AbsolutePath);
        Assert.Contains("@microsoft.graph.conflictBehavior=rename", req.Uri.Query, StringComparison.Ordinal);
        Assert.Equal("Bearer token-1", req.Auth);
        Assert.Equal("hello", req.Body);
        Assert.Equal("application/octet-stream", raw[0].Content!.Headers.ContentType!.MediaType);
        Assert.Equal("drive-1", item.ParentReference!.DriveId);
        Assert.Equal(bytes.Length, reported);
    }

    [Fact]
    public async Task Large_file_uses_upload_session_chunks_without_token_on_upload_url()
    {
        var length = (int)AttachmentPolicy.SimpleUploadLimit + 10;
        var ranges = new List<string>();
        var (client, stub, _) = Create((req, n) =>
        {
            if (n == 1)
            {
                return StubHandler.Json($$"""{"uploadUrl":"{{UploadUrl}}","expirationDateTime":"2026-11-28T00:00:00Z","nextExpectedRanges":["0-"]}""");
            }

            var range = req.Content!.Headers.ContentRange!;
            ranges.Add($"{range.From}-{range.To}/{range.Length}");
            return range.To + 1 == range.Length
                ? StubHandler.Json(DriveItemJson, HttpStatusCode.Created)
                : StubHandler.Json($$"""{"nextExpectedRanges":["{{range.To + 1}}-"]}""", HttpStatusCode.Accepted);
        });
        client.ChunkSize = (int)AttachmentPolicy.SimpleUploadLimit / 2;
        var data = new byte[length];
        new Random(1).NextBytes(data);
        var progress = new List<long>();
        var item = await client.UploadChatFileAsync("big.bin", new MemoryStream(data), length, new SyncProgress(progress.Add), CancellationToken.None);

        Assert.Equal("item-1", item.Id);
        var create = stub.Requests[0];
        Assert.Equal(HttpMethod.Post, create.Method);
        Assert.Equal("/v1.0/me/drive/root:/Microsoft%20Teams%20Chat%20Files/big.bin:/createUploadSession", create.Uri.AbsolutePath);
        using (var body = JsonDocument.Parse(create.Body!))
        {
            Assert.Equal("rename", body.RootElement.GetProperty("item").GetProperty("@microsoft.graph.conflictBehavior").GetString());
        }

        var chunks = stub.Requests.Skip(1).ToList();
        Assert.Equal(3, chunks.Count);
        Assert.All(chunks, c =>
        {
            Assert.Equal(HttpMethod.Put, c.Method);
            Assert.Equal(new Uri(UploadUrl), c.Uri);
            Assert.Null(c.Auth); // pre-authenticated URL: the user's token is never sent to it
        });
        var half = AttachmentPolicy.SimpleUploadLimit / 2;
        Assert.Equal([$"0-{half - 1}/{length}", $"{half}-{(2 * half) - 1}/{length}", $"{2 * half}-{length - 1}/{length}"], ranges);
        Assert.Equal(length, progress[^1]);
    }

    [Fact]
    public async Task Failed_chunk_is_retried_after_asking_the_session_where_to_resume()
    {
        var length = (int)AttachmentPolicy.SimpleUploadLimit + 8;
        var putCount = 0;
        var (client, stub, _) = Create((req, n) =>
        {
            if (n == 1)
            {
                return StubHandler.Json($$"""{"uploadUrl":"{{UploadUrl}}"}""");
            }

            if (req.Method == HttpMethod.Get)
            {
                return StubHandler.Json("""{"nextExpectedRanges":["0-"]}""");
            }

            putCount++;
            if (putCount == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            var range = req.Content!.Headers.ContentRange!;
            return range.To + 1 == range.Length
                ? StubHandler.Json(DriveItemJson, HttpStatusCode.OK)
                : StubHandler.Json($$"""{"nextExpectedRanges":["{{range.To + 1}}-"]}""", HttpStatusCode.Accepted);
        });
        client.ChunkSize = length; // one chunk
        var item = await client.UploadChatFileAsync("big.bin", new MemoryStream(new byte[length]), length, null, CancellationToken.None);

        Assert.Equal("item-1", item.Id);
        Assert.Equal([HttpMethod.Post, HttpMethod.Put, HttpMethod.Get, HttpMethod.Put], stub.Requests.Select(r => r.Method));
    }

    [Fact]
    public async Task Upload_session_that_keeps_failing_is_deleted_and_reported()
    {
        var length = (int)AttachmentPolicy.SimpleUploadLimit + 8;
        var (client, stub, _) = Create((req, n) => n == 1
            ? StubHandler.Json($$"""{"uploadUrl":"{{UploadUrl}}"}""")
            : req.Method == HttpMethod.Get ? StubHandler.Json("""{"nextExpectedRanges":["0-"]}""") : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        client.ChunkSize = length;
        await Assert.ThrowsAsync<GraphServiceException>(() => client.UploadChatFileAsync("big.bin", new MemoryStream(new byte[length]), length, null, CancellationToken.None));
        Assert.Equal(HttpMethod.Delete, stub.Requests[^1].Method);
        Assert.Equal(GraphClient.ChunkAttempts, stub.Requests.Count(r => r.Method == HttpMethod.Put));
    }

    [Fact]
    public async Task Upload_session_url_must_be_https()
    {
        var length = (int)AttachmentPolicy.SimpleUploadLimit + 1;
        var (client, stub, _) = Create((_, _) => StubHandler.Json("""{"uploadUrl":"http://insecure.example/upload"}"""));
        await Assert.ThrowsAsync<GraphServiceException>(() => client.UploadChatFileAsync("x.bin", new MemoryStream(new byte[length]), length, null, CancellationToken.None));
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task Channel_upload_goes_into_the_channel_files_folder()
    {
        var (client, stub, _) = Create((_, n) => n == 1
            ? StubHandler.Json("""{"id":"folder-9","name":"General","parentReference":{"driveId":"b!site-drive"}}""")
            : StubHandler.Json(DriveItemJson, HttpStatusCode.Created));
        var folder = await client.GetChannelFilesFolderAsync("team-1", "19:abc@thread.tacv2", CancellationToken.None);
        await client.UploadToFolderAsync(folder.ParentReference!.DriveId!, folder.Id, "plan.docx", new MemoryStream([1, 2, 3]), 3, null, CancellationToken.None);

        Assert.Equal("/v1.0/teams/team-1/channels/19%3Aabc%40thread.tacv2/filesFolder", stub.Requests[0].Uri.AbsolutePath);
        Assert.Equal("/v1.0/drives/b%21site-drive/items/folder-9:/plan.docx:/content", stub.Requests[1].Uri.AbsolutePath);
    }

    [Fact]
    public async Task Invite_grants_read_without_email_by_object_id()
    {
        var (client, stub, _) = Create((_, _) => StubHandler.Json("""{"value":[]}"""));
        await client.GrantReadAccessAsync("drive-1", "item-1", ["u2", "U2", "u3"], CancellationToken.None);
        var req = Assert.Single(stub.Requests);
        Assert.Equal("/v1.0/drives/drive-1/items/item-1/invite", req.Uri.AbsolutePath);
        using var body = JsonDocument.Parse(req.Body!);
        var root = body.RootElement;
        Assert.Equal(["u2", "u3"], root.GetProperty("recipients").EnumerateArray().Select(r => r.GetProperty("objectId").GetString()));
        Assert.Equal("read", root.GetProperty("roles")[0].GetString());
        Assert.True(root.GetProperty("requireSignIn").GetBoolean());
        Assert.False(root.GetProperty("sendInvitation").GetBoolean());
        Assert.False(root.GetProperty("recipients")[0].TryGetProperty("email", out _));
    }

    [Fact]
    public async Task Message_with_image_sends_hosted_content_referenced_by_temporary_id()
    {
        var (client, stub, _) = Create((_, _) => StubHandler.Json("""{"id":"m1","body":{"contentType":"html","content":""}}""", HttpStatusCode.Created));
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        var message = OutgoingMessageBuilder.Build("look", null, null, [new OutgoingImage(png, "image/png"), new OutgoingImage([0xFF, 0xD8, 0xFF], "image/jpeg")], []);
        await client.SendMessageAsync("19:chat", message, null, CancellationToken.None);

        using var body = JsonDocument.Parse(stub.Requests[0].Body!);
        var root = body.RootElement;
        var html = root.GetProperty("body").GetProperty("content").GetString()!;
        Assert.StartsWith("<p>look</p>", html, StringComparison.Ordinal);
        Assert.Contains("<img src=\"../hostedContents/1/$value\"", html, StringComparison.Ordinal);
        Assert.Contains("<img src=\"../hostedContents/2/$value\"", html, StringComparison.Ordinal);
        var hosted = root.GetProperty("hostedContents");
        Assert.Equal(2, hosted.GetArrayLength());
        Assert.Equal("1", hosted[0].GetProperty("@microsoft.graph.temporaryId").GetString());
        Assert.Equal(Convert.ToBase64String(png), hosted[0].GetProperty("contentBytes").GetString());
        Assert.Equal("image/png", hosted[0].GetProperty("contentType").GetString());
        Assert.Equal("2", hosted[1].GetProperty("@microsoft.graph.temporaryId").GetString());
        Assert.False(root.TryGetProperty("attachments", out _));
    }

    [Fact]
    public async Task Message_with_file_sends_reference_attachment_matching_body_tag()
    {
        var (client, stub, _) = Create((_, _) => StubHandler.Json("""{"id":"m1","body":{"contentType":"html","content":""}}""", HttpStatusCode.Created));
        var file = new OutgoingFileReference("153fa47d-18c9-4179-be08-9879815a9f90", "report (1).pdf", "https://contoso-my.sharepoint.com/personal/me/Documents/report.pdf");
        var message = OutgoingMessageBuilder.Build("", null, null, [], [file]);
        await client.SendChannelMessageAsync("team-1", "19:abc@thread.tacv2", message, null, CancellationToken.None);

        using var body = JsonDocument.Parse(stub.Requests[0].Body!);
        var root = body.RootElement;
        Assert.Equal("<attachment id=\"153fa47d-18c9-4179-be08-9879815a9f90\"></attachment>", root.GetProperty("body").GetProperty("content").GetString());
        var att = Assert.Single(root.GetProperty("attachments").EnumerateArray());
        Assert.Equal("153fa47d-18c9-4179-be08-9879815a9f90", att.GetProperty("id").GetString());
        Assert.Equal("reference", att.GetProperty("contentType").GetString());
        Assert.Equal(file.ContentUrl, att.GetProperty("contentUrl").GetString());
        Assert.Equal("report (1).pdf", att.GetProperty("name").GetString());
        Assert.False(att.TryGetProperty("content", out _));
        Assert.False(root.TryGetProperty("hostedContents", out _));
    }

    [Fact]
    public void Builder_encodes_attachment_ids_and_keeps_text_only_messages_unchanged()
    {
        Assert.Equal(OutgoingMessageBuilder.Build("hi").Html, OutgoingMessageBuilder.Build("hi", null, null, [], []).Html);
        var m = OutgoingMessageBuilder.Build("a", null, null, [], [new OutgoingFileReference("x\"><script>", "n", "https://e.example/f")]);
        Assert.DoesNotContain("<script>", m.Html, StringComparison.Ordinal);
        Assert.True(m.HasAttachments);
    }

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 }, "image/png")]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "image/jpeg")]
    [InlineData(new byte[] { (byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a' }, "image/gif")]
    [InlineData(new byte[] { (byte)'B', (byte)'M', 0, 0 }, "image/bmp")]
    [InlineData(new byte[] { (byte)'%', (byte)'P', (byte)'D', (byte)'F' }, null)]
    [InlineData(new byte[] { (byte)'<', (byte)'s', (byte)'v', (byte)'g' }, null)]
    [InlineData(new byte[0], null)]
    public void SniffImageType_accepts_only_known_signatures(byte[] head, string? expected) =>
        Assert.Equal(expected, AttachmentPolicy.SniffImageType(head));

    [Fact]
    public void Local_file_validation_rejects_relative_device_missing_empty_large_and_directories()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tf-attach-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var ok = Path.Combine(dir, "ok.txt");
            File.WriteAllText(ok, "data");
            var empty = Path.Combine(dir, "empty.txt");
            File.WriteAllBytes(empty, []);

            Assert.True(AttachmentPolicy.TryValidateLocalFile(ok, 100, out var info, out _));
            Assert.Equal(4, info!.Length);
            Assert.False(AttachmentPolicy.TryValidateLocalFile(ok, 3, out _, out var tooBig));
            Assert.Contains("larger", tooBig, StringComparison.Ordinal);
            Assert.False(AttachmentPolicy.TryValidateLocalFile(empty, 100, out _, out _));
            Assert.False(AttachmentPolicy.TryValidateLocalFile(dir, 100, out _, out _));
            Assert.False(AttachmentPolicy.TryValidateLocalFile(Path.Combine(dir, "missing.txt"), 100, out _, out _));
            Assert.False(AttachmentPolicy.TryValidateLocalFile("relative.txt", 100, out _, out _));
            Assert.False(AttachmentPolicy.TryValidateLocalFile(@"\\?\" + ok, 100, out _, out _));
            Assert.False(AttachmentPolicy.TryValidateLocalFile(@"\\.\PhysicalDrive0", 100, out _, out _));
            Assert.False(AttachmentPolicy.TryValidateLocalFile(null, 100, out _, out _));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Symlinks_are_rejected_when_the_platform_allows_creating_one()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tf-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var target = Path.Combine(dir, "target.txt");
            File.WriteAllText(target, "data");
            var link = Path.Combine(dir, "link.txt");
            try
            {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // creating symlinks needs Developer Mode or admin on Windows
            }

            Assert.False(AttachmentPolicy.TryValidateLocalFile(link, 100, out _, out _));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(@"C:\secret\..\report.pdf", "report.pdf")]
    [InlineData("a:b?.txt", "a_b_.txt")]
    [InlineData("~$draft.docx", "_$draft.docx")]
    [InlineData("50% #1.txt", "50_ _1.txt")]
    [InlineData("CON.txt", "_CON.txt")]
    public void UploadName_strips_paths_and_characters_OneDrive_rejects(string input, string expected) =>
        Assert.Equal(expected, AttachmentPolicy.UploadName(input));

    [Fact]
    public void AttachmentId_comes_from_the_etag_guid()
    {
        Assert.Equal("153fa47d-18c9-4179-be08-9879815a9f90", AttachmentPolicy.AttachmentIdFromETag("\"{153FA47D-18C9-4179-BE08-9879815A9F90},2\""));
        Assert.True(Guid.TryParse(AttachmentPolicy.AttachmentIdFromETag(null), out _));
        Assert.True(Guid.TryParse(AttachmentPolicy.AttachmentIdFromETag("garbage"), out _));
    }

    [Fact]
    public void NextOffset_reads_first_expected_range()
    {
        Assert.Equal(26214400, GraphClient.NextOffset(new Graph.Dto.GraphUploadSession { NextExpectedRanges = ["26214400-"] }));
        Assert.Equal(5, GraphClient.NextOffset(new Graph.Dto.GraphUploadSession { NextExpectedRanges = ["5-9", "20-"] }));
        Assert.Null(GraphClient.NextOffset(new Graph.Dto.GraphUploadSession()));
    }

    /// <summary>Synchronous IProgress (Progress&lt;T&gt; posts to the thread pool, which makes assertions racy).</summary>
    private sealed class SyncProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }
}
