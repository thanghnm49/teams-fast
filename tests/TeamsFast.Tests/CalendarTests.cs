using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using TeamsFast.Core.Configuration;
using TeamsFast.Core.Models;
using TeamsFast.Graph;
using TeamsFast.Graph.Dto;
using TeamsFast.Graph.Http;
using TeamsFast.Sync;

namespace TeamsFast.Tests;

public class CalendarTests
{
    private static readonly TimeZoneInfo Hanoi = CalendarAgenda.ResolveZone("SE Asia Standard Time", TimeZoneInfo.Utc);

    private static (GraphClient Client, StubHandler Stub, List<string?> Prefer) Create(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var prefer = new List<string?>();
        var stub = new StubHandler((req, n) =>
        {
            prefer.Add(req.Headers.TryGetValues("Prefer", out var v) ? v.Single() : null);
            return respond(req, n);
        });
        var retry = new GraphRetryHandler(new RetryPolicy { BaseDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(5), MaxAttempts = 1 }, NullLogger.Instance) { InnerHandler = stub };
        var auth = new GraphAuthHandler(new FakeTokens()) { InnerHandler = retry };
        var http = new HttpClient(auth) { BaseAddress = new Uri(GraphClient.BaseUrl) };
        return (new GraphClient(http, NullLogger<GraphClient>.Instance), stub, prefer);
    }

    private const string EventJson = """
        {"id":"e1","subject":"Stand-up","isAllDay":false,"isCancelled":false,"showAs":"busy","webLink":"https://outlook.office.com/calendar/item/e1",
         "start":{"dateTime":"2026-11-27T09:30:00.0000000","timeZone":"SE Asia Standard Time"},
         "end":{"dateTime":"2026-11-27T09:45:00.0000000","timeZone":"SE Asia Standard Time"},
         "location":{"displayName":"Room 3A"},"organizer":{"emailAddress":{"name":"Lan","address":"lan@example.invalid"}},
         "onlineMeeting":{"joinUrl":"https://teams.microsoft.com/l/meetup-join/abc"}}
        """;

    [Fact]
    public async Task CalendarView_sends_window_select_orderby_and_prefer_timezone_on_every_page()
    {
        var (client, stub, prefer) = Create((_, n) => StubHandler.Json(n == 1
            ? "{\"value\":[" + EventJson + "],\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/me/calendarView?$skiptoken=2\"}"
            : "{\"value\":[]}"));
        var start = new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.FromHours(7));
        var events = await client.GetCalendarViewAsync(start, start.AddDays(8), "SE Asia Standard Time", CancellationToken.None);

        Assert.Single(events);
        Assert.Equal(2, stub.Requests.Count);
        var query = Uri.UnescapeDataString(stub.Requests[0].Uri.Query);
        Assert.StartsWith("/v1.0/me/calendarView", stub.Requests[0].Uri.AbsolutePath, StringComparison.Ordinal);
        Assert.Contains("startDateTime=2026-11-26T17:00:00.000Z", query, StringComparison.Ordinal);
        Assert.Contains("endDateTime=2026-12-04T17:00:00.000Z", query, StringComparison.Ordinal);
        Assert.Contains("$orderby=start/dateTime", query, StringComparison.Ordinal);
        Assert.Contains("$select=id,subject,start,end,isAllDay", query, StringComparison.Ordinal);
        Assert.Contains("onlineMeeting", query, StringComparison.Ordinal);
        Assert.DoesNotContain("body", query, StringComparison.Ordinal);
        Assert.All(prefer, p => Assert.Equal("outlook.timezone=\"SE Asia Standard Time\"", p));
    }

    [Fact]
    public async Task CalendarView_rejects_nextLink_outside_graph()
    {
        var (client, _, _) = Create((_, _) => StubHandler.Json("{\"value\":[],\"@odata.nextLink\":\"https://evil.example/steal\"}"));
        var start = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<GraphServiceException>(() => client.GetCalendarViewAsync(start, start.AddDays(1), "UTC", CancellationToken.None));
    }

    [Fact]
    public void Mapper_converts_wall_clock_in_event_zone_and_keeps_safe_links_only()
    {
        var dto = System.Text.Json.JsonSerializer.Deserialize(EventJson, GraphJsonContext.Default.GraphEvent)!;
        var e = GraphMapper.ToCalendarEvent(dto, TimeZoneInfo.Utc)!;
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 2, 30, 0, TimeSpan.Zero), e.Start.ToUniversalTime());
        Assert.Equal(TimeSpan.FromMinutes(15), e.End - e.Start);
        Assert.Equal("Room 3A", e.Location);
        Assert.Equal("Lan", e.OrganizerName);
        Assert.Equal("https://teams.microsoft.com/l/meetup-join/abc", e.JoinUrl);

        dto.OnlineMeeting = new GraphOnlineMeeting { JoinUrl = "javascript:alert(1)" };
        dto.Subject = "  ";
        var unsafeLink = GraphMapper.ToCalendarEvent(dto, TimeZoneInfo.Utc)!;
        Assert.Null(unsafeLink.JoinUrl);
        Assert.Equal("(No title)", unsafeLink.Subject);

        dto.Start = new GraphDateTimeTimeZone { DateTime = "not a date", TimeZone = "UTC" };
        Assert.Null(GraphMapper.ToCalendarEvent(dto, TimeZoneInfo.Utc));
    }

    [Theory]
    [InlineData("UTC")]
    [InlineData("Asia/Ho_Chi_Minh")]
    [InlineData("SE Asia Standard Time")]
    public void ResolveZone_accepts_windows_iana_and_utc(string name)
    {
        var zone = CalendarAgenda.ResolveZone(name, TimeZoneInfo.Local);
        Assert.Equal(name == "UTC" ? TimeSpan.Zero : TimeSpan.FromHours(7), zone.BaseUtcOffset);
        Assert.Same(TimeZoneInfo.Local, CalendarAgenda.ResolveZone("Not/AZone", TimeZoneInfo.Local));
    }

    private static CalendarEvent Ev(string id, DateTimeOffset start, TimeSpan length, bool allDay = false, bool cancelled = false) =>
        new() { Id = id, Subject = id, Start = start, End = start + length, IsAllDay = allDay, IsCancelled = cancelled };

    [Fact]
    public void Group_orders_all_day_first_spreads_multi_day_events_and_skips_empty_days()
    {
        var now = new DateTimeOffset(2026, 11, 27, 8, 0, 0, TimeSpan.FromHours(7));
        var today = new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.FromHours(7));
        var events = new[]
        {
            Ev("late", today.AddHours(15), TimeSpan.FromHours(1)),
            Ev("early", today.AddHours(9), TimeSpan.FromMinutes(15)),
            Ev("sprint", today, TimeSpan.FromDays(3), allDay: true),
            Ev("next-week", today.AddDays(6).AddHours(10), TimeSpan.FromHours(1)),
            Ev("outside", today.AddDays(9), TimeSpan.FromHours(1)),
        };
        var days = CalendarAgenda.Group(events, now, Hanoi);

        Assert.Equal([new DateOnly(2026, 11, 27), new DateOnly(2026, 11, 28), new DateOnly(2026, 11, 29), new DateOnly(2026, 12, 3)], days.Select(d => d.Date));
        Assert.Equal(["sprint", "early", "late"], days[0].Events.Select(e => e.Id));
        Assert.Equal(["sprint"], days[2].Events.Select(e => e.Id));
        Assert.DoesNotContain(days, d => d.Events.Any(e => e.Id == "outside"));
    }

    [Fact]
    public void Window_starts_at_local_midnight_and_spans_eight_days()
    {
        var (start, end) = CalendarAgenda.Window(new DateTimeOffset(2026, 11, 27, 1, 0, 0, TimeSpan.Zero), Hanoi);
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.FromHours(7)), start);
        Assert.Equal(TimeSpan.FromDays(8), end - start);
    }

    [Fact]
    public void DueReminders_fire_once_within_five_minutes_for_timed_active_events()
    {
        var now = new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
        var events = new[]
        {
            Ev("soon", now.AddMinutes(4), TimeSpan.FromMinutes(30)),
            Ev("edge", now.AddMinutes(5), TimeSpan.FromMinutes(30)),
            Ev("later", now.AddMinutes(6), TimeSpan.FromMinutes(30)),
            Ev("started", now.AddMinutes(-1), TimeSpan.FromMinutes(30)),
            Ev("allday", now.AddMinutes(3), TimeSpan.FromDays(1), allDay: true),
            Ev("cancelled", now.AddMinutes(3), TimeSpan.FromMinutes(30), cancelled: true),
        };
        var notified = new HashSet<string>();
        var due = CalendarAgenda.DueReminders(events, now, notified);
        Assert.Equal(["soon", "edge"], due.Select(e => e.Id));

        foreach (var e in due)
        {
            notified.Add(CalendarAgenda.ReminderKey(e));
        }

        Assert.Equal(["later"], CalendarAgenda.DueReminders(events, now.AddMinutes(1), notified).Select(e => e.Id));

        // A rescheduled occurrence (new start) is announced again.
        var moved = events[0] with { Start = now.AddMinutes(2) };
        Assert.Single(CalendarAgenda.DueReminders([moved], now, notified));
    }

    [Fact]
    public async Task Service_reports_not_consented_on_403_and_keeps_events_on_failure()
    {
        var status = HttpStatusCode.OK;
        var (client, _, _) = Create((_, _) => status == HttpStatusCode.OK
            ? StubHandler.Json("{\"value\":[" + EventJson + "]}")
            : StubHandler.Json("{\"error\":{\"code\":\"ErrorAccessDenied\",\"message\":\"Access is denied.\"}}", status));
        await using var service = new CalendarService(client, NullLogger<CalendarService>.Instance, zone: Hanoi);
        var raised = new List<CalendarStatus>();
        service.StatusChanged += (_, s) => raised.Add(s);

        Assert.Equal(CalendarStatus.Ok, await service.RefreshOnceAsync(CancellationToken.None));
        Assert.Single(service.Events);

        status = HttpStatusCode.ServiceUnavailable;
        Assert.Equal(CalendarStatus.Failed, await service.RefreshOnceAsync(CancellationToken.None));
        Assert.Single(service.Events);

        status = HttpStatusCode.Forbidden;
        Assert.Equal(CalendarStatus.NotConsented, await service.RefreshOnceAsync(CancellationToken.None));
        Assert.Equal([CalendarStatus.Failed, CalendarStatus.NotConsented], raised);
    }

    [Fact]
    public void Config_defaults_include_calendar_and_chat_files_but_not_channel_files()
    {
        var config = new AppConfig { ClientId = Guid.NewGuid().ToString(), TenantId = "contoso.onmicrosoft.com" };
        Assert.True(config.HasCalendarAccess);
        Assert.True(config.HasChatFileAccess);
        Assert.False(config.HasChannelFileAccess);
        Assert.False((config with { Scopes = ["User.Read"] }).HasCalendarAccess);
    }
}
