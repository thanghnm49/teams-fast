namespace TeamsFast.Core.Models;

/// <summary>A calendar event from GET /me/calendarView, already converted to absolute times.</summary>
public sealed record CalendarEvent
{
    public required string Id { get; init; }

    public string Subject { get; init; } = string.Empty;

    public DateTimeOffset Start { get; init; }

    public DateTimeOffset End { get; init; }

    public bool IsAllDay { get; init; }

    public bool IsCancelled { get; init; }

    public string? Location { get; init; }

    public string? OrganizerName { get; init; }

    /// <summary>Teams join link (<c>onlineMeeting.joinUrl</c>), if any.</summary>
    public string? JoinUrl { get; init; }

    /// <summary>free, tentative, busy, oof, workingElsewhere, unknown.</summary>
    public string? ShowAs { get; init; }

    public string? WebLink { get; init; }
}

/// <summary>One day of the agenda with its events (all-day events first, then by start time).</summary>
public sealed record AgendaDay(DateOnly Date, IReadOnlyList<CalendarEvent> Events);

public static class CalendarAgenda
{
    /// <summary>Days shown: today plus the next 7 days.</summary>
    public const int Days = 8;

    /// <summary>A "starting soon" toast is shown this long before an event starts.</summary>
    public static readonly TimeSpan ReminderLead = TimeSpan.FromMinutes(5);

    /// <summary>Start (inclusive, local midnight today) and end (exclusive) of the agenda window.</summary>
    public static (DateTimeOffset Start, DateTimeOffset End) Window(DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var startLocal = local.Date;
        var endLocal = startLocal.AddDays(Days);
        return (new DateTimeOffset(startLocal, zone.GetUtcOffset(startLocal)), new DateTimeOffset(endLocal, zone.GetUtcOffset(endLocal)));
    }

    /// <summary>
    /// Groups events by local day for each of the <see cref="Days"/> days from <paramref name="now"/>'s date. Events spanning several
    /// days (including multi-day all-day events) appear on each day they cover. Days without events are omitted.
    /// </summary>
    public static IReadOnlyList<AgendaDay> Group(IEnumerable<CalendarEvent> events, DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).Date);
        var list = events.ToList();
        var days = new List<AgendaDay>();
        for (var d = 0; d < Days; d++)
        {
            var date = today.AddDays(d);
            var dayStart = date.ToDateTime(TimeOnly.MinValue);
            var dayEnd = dayStart.AddDays(1);
            var onDay = list
                .Where(e =>
                {
                    var s = TimeZoneInfo.ConvertTime(e.Start, zone).DateTime;
                    var en = TimeZoneInfo.ConvertTime(e.End, zone).DateTime;
                    return s < dayEnd && (en > dayStart || (en == s && s >= dayStart));
                })
                .OrderByDescending(e => e.IsAllDay)
                .ThenBy(e => e.Start)
                .ThenBy(e => e.Subject, StringComparer.CurrentCulture)
                .ToList();
            if (onDay.Count > 0)
            {
                days.Add(new AgendaDay(date, onDay));
            }
        }

        return days;
    }

    /// <summary>
    /// Timed, non-cancelled events starting within <see cref="ReminderLead"/> of <paramref name="now"/> (and not yet started) whose id
    /// is not in <paramref name="alreadyNotified"/>. The caller adds returned ids to the set so each event is announced once.
    /// </summary>
    public static IReadOnlyList<CalendarEvent> DueReminders(IEnumerable<CalendarEvent> events, DateTimeOffset now, IReadOnlySet<string> alreadyNotified) =>
        events
            .Where(e => !e.IsAllDay && !e.IsCancelled && e.Start > now && e.Start - now <= ReminderLead && !alreadyNotified.Contains(ReminderKey(e)))
            .OrderBy(e => e.Start)
            .ToList();

    /// <summary>Key for the once-per-event rule; includes the start so a rescheduled event is announced again.</summary>
    public static string ReminderKey(CalendarEvent e) => e.Id + "@" + e.Start.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Maps a Graph/Outlook time zone name (Windows id like "SE Asia Standard Time", IANA id, or "UTC") to a TimeZoneInfo.</summary>
    public static TimeZoneInfo ResolveZone(string? name, TimeZoneInfo fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        if (string.Equals(name, "UTC", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "tzone://Microsoft/Utc", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(name);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var win) && TryFind(win, out var z) ? z : fallback;
        }
    }

    /// <summary>The Windows time zone name for the Prefer: outlook.timezone header (Graph accepts Windows names and IANA ids).</summary>
    public static string PreferredZoneName(TimeZoneInfo zone) =>
        zone.HasIanaId && TimeZoneInfo.TryConvertIanaIdToWindowsId(zone.Id, out var win) ? win : zone.Id;

    private static bool TryFind(string id, out TimeZoneInfo zone)
    {
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = TimeZoneInfo.Utc;
            return false;
        }
    }
}
