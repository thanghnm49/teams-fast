using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TeamsFast.App.Controls;
using TeamsFast.Core.Models;
using TeamsFast.Sync;

namespace TeamsFast.App.ViewModels;

public sealed class CalendarEventViewModel(CalendarEvent model, DateOnly day)
{
    public CalendarEvent Model { get; } = model;

    public string Subject => Model.Subject;

    public string TimeText
    {
        get
        {
            if (Model.IsAllDay)
            {
                return "All day";
            }

            var start = Model.Start.ToLocalTime();
            var end = Model.End.ToLocalTime();
            var s = DateOnly.FromDateTime(start.Date) == day ? start.ToString("t", CultureInfo.CurrentCulture) : "…";
            var e = DateOnly.FromDateTime(end.Date) == day ? end.ToString("t", CultureInfo.CurrentCulture) : "…";
            return s + " – " + e;
        }
    }

    public string? Details => string.Join(" · ", new[] { Model.Location, Model.OrganizerName is null ? null : "Organizer: " + Model.OrganizerName }
        .Where(x => !string.IsNullOrWhiteSpace(x))) is { Length: > 0 } d ? d : null;

    public bool CanJoin => Model.JoinUrl is not null && !Model.IsCancelled;

    public bool IsCancelled => Model.IsCancelled;

    public bool IsAllDay => Model.IsAllDay;

    /// <summary>free / tentative / busy / oof / workingElsewhere — drives the colored bar.</summary>
    public string ShowAs => Model.ShowAs ?? "busy";

    public string AccessibleText => $"{Subject}, {TimeText}" + (Details is null ? string.Empty : ", " + Details) + (IsCancelled ? ", cancelled" : string.Empty);
}

public sealed class AgendaDayViewModel(AgendaDay day, DateOnly today)
{
    public string Header { get; } =
        day.Date == today ? "Today · " + day.Date.ToString("dddd d MMMM", CultureInfo.CurrentCulture)
        : day.Date == today.AddDays(1) ? "Tomorrow · " + day.Date.ToString("dddd d MMMM", CultureInfo.CurrentCulture)
        : day.Date.ToString("dddd d MMMM", CultureInfo.CurrentCulture);

    public IReadOnlyList<CalendarEventViewModel> Events { get; } = day.Events.Select(e => new CalendarEventViewModel(e, day.Date)).ToList();
}

/// <summary>Read-only agenda for today and the next 7 days (GET /me/calendarView), with a Join button for Teams meetings.</summary>
public sealed partial class CalendarViewModel : ObservableObject
{
    private readonly CalendarService? _service;

    public CalendarViewModel(CalendarService? service, string? notice)
    {
        _service = service;
        Notice = notice;
        IsLoading = service is not null && notice is null;
    }

    public ObservableCollection<AgendaDayViewModel> Days { get; } = [];

    /// <summary>Informational text (scope not configured or not consented, refresh failed). Never a warning.</summary>
    [ObservableProperty]
    public partial string? Notice { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string? UpdatedText { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    public void Apply(IReadOnlyList<CalendarEvent> events)
    {
        var now = DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(now.Date);
        Days.Clear();
        foreach (var day in CalendarAgenda.Group(events, now, TimeZoneInfo.Local))
        {
            Days.Add(new AgendaDayViewModel(day, today));
        }

        IsLoading = false;
        IsEmpty = Days.Count == 0;
        UpdatedText = "Updated " + now.ToString("t", CultureInfo.CurrentCulture) + " · refreshes every " + (int)(_service?.Interval.TotalMinutes ?? 5) + " min";
        if (Notice is not null && _service?.Status == CalendarStatus.Ok)
        {
            Notice = null;
        }
    }

    public void ApplyStatus(CalendarStatus status)
    {
        IsLoading = false;
        Notice = status switch
        {
            CalendarStatus.NotConsented => "Your calendar isn't available: Calendars.Read hasn't been consented for this app. Ask your administrator, or sign in again to grant it.",
            CalendarStatus.Failed => Days.Count > 0 ? "Couldn't refresh the calendar; showing the last agenda." : "Couldn't load the calendar. It will retry automatically.",
            _ => null,
        };
    }

    [RelayCommand]
    private void Refresh()
    {
        if (_service is not null)
        {
            IsLoading = Days.Count == 0;
            _service.Refresh();
        }
    }

    [RelayCommand]
    private static void Join(CalendarEventViewModel? item)
    {
        if (item?.Model.JoinUrl is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            MessageBodyView.OpenExternal(uri);
        }
    }

    [RelayCommand]
    private static void OpenInOutlook(CalendarEventViewModel? item)
    {
        if (item?.Model.WebLink is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            MessageBodyView.OpenExternal(uri);
        }
    }
}
