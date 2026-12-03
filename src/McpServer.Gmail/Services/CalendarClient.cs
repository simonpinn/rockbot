using System.Globalization;
using System.Text.Json;

namespace McpServer.Gmail.Services;

public sealed record CalendarInfo(string Id, string? Summary, string? TimeZone, bool Primary, string? AccessRole);

public sealed record EventSummary(
    string Id, string? Summary, JsonElement Start, JsonElement End, string? Location,
    string Status, int AttendeeCount, string? Organizer, string? HtmlLink);

public sealed record EventPage(IReadOnlyList<EventSummary> Events, string? NextPageToken);

public sealed record AttendeeInfo(string? Email, string? ResponseStatus);

public sealed record EventDetail(
    string Id, string? Summary, string? Description, string? Location, JsonElement Start, JsonElement End,
    string Status, string? Organizer, IReadOnlyList<AttendeeInfo> Attendees, string? HtmlLink, string? ConferenceLink);

/// <summary>Read-only Google Calendar access for the same accounts <see cref="GmailClient"/> reads mail for.</summary>
public sealed class CalendarClient(CalendarApi api, GmailTimeZone zone)
{
    public async Task<IReadOnlyList<CalendarInfo>> ListCalendarsAsync(string account, CancellationToken ct)
    {
        using var doc = await api.GetAsync(account, "users/me/calendarList", ct);
        return doc.RootElement.TryGetProperty("items", out var items)
            ? items.EnumerateArray().Select(ToCalendarInfo).ToList()
            : [];
    }

    public async Task<EventPage> ListEventsAsync(
        string account, string calendarId, DateTime timeMin, DateTime timeMax, string? query, int top, string? pageToken, CancellationToken ct)
    {
        var parameters = new List<(string Key, string Value)>
        {
            ("timeMin", Instant(timeMin)), ("timeMax", Instant(timeMax)),
            ("singleEvents", "true"), ("orderBy", "startTime"),
            ("maxResults", top.ToString(CultureInfo.InvariantCulture))
        };
        if (!string.IsNullOrEmpty(query))
            parameters.Add(("q", query));
        if (pageToken is not null)
            parameters.Add(("pageToken", pageToken));

        var path = $"calendars/{Uri.EscapeDataString(calendarId)}/events?" +
                    string.Join("&", parameters.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
        using var doc = await api.GetAsync(account, path, ct);
        var events = doc.RootElement.TryGetProperty("items", out var items)
            ? items.EnumerateArray().Where(Keep).Select(ToSummary).ToList()
            : [];
        return new EventPage(events, Str(doc.RootElement, "nextPageToken"));
    }

    public async Task<EventDetail> GetEventAsync(string account, string calendarId, string eventId, CancellationToken ct)
    {
        var path = $"calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}";
        using var doc = await api.GetAsync(account, path, ct);
        var e = doc.RootElement;
        return new EventDetail(
            Id: e.GetProperty("id").GetString()!,
            Summary: Str(e, "summary"),
            Description: Str(e, "description"),
            Location: Str(e, "location"),
            Start: Time(e, "start"),
            End: Time(e, "end"),
            Status: Str(e, "status") ?? "confirmed",
            Organizer: e.TryGetProperty("organizer", out var o) ? FormatOrganizer(o) : null,
            Attendees: e.TryGetProperty("attendees", out var at) && at.ValueKind == JsonValueKind.Array
                ? at.EnumerateArray().Select(a => new AttendeeInfo(Str(a, "email"), Str(a, "responseStatus"))).ToList()
                : [],
            HtmlLink: Str(e, "htmlLink"),
            ConferenceLink: ConferenceLink(e));
    }

    private static string? ConferenceLink(JsonElement e)
    {
        var hangout = Str(e, "hangoutLink");
        if (hangout is not null)
            return hangout;

        if (!e.TryGetProperty("conferenceData", out var cd) || !cd.TryGetProperty("entryPoints", out var points) || points.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var p in points.EnumerateArray())
        {
            if (Str(p, "entryPointType") == "video")
                return Str(p, "uri");
        }
        return null;
    }

    /// <summary>Keep an event unless it's cancelled, or the account declined it as an attendee.</summary>
    private static bool Keep(JsonElement e) => Str(e, "status") != "cancelled" && !IsDeclinedBySelf(e);

    private static bool IsDeclinedBySelf(JsonElement e) =>
        e.TryGetProperty("attendees", out var attendees) && attendees.ValueKind == JsonValueKind.Array &&
        attendees.EnumerateArray().Any(a =>
            a.TryGetProperty("self", out var self) && self.ValueKind == JsonValueKind.True && Str(a, "responseStatus") == "declined");

    private static EventSummary ToSummary(JsonElement e) => new(
        Id: e.GetProperty("id").GetString()!,
        Summary: Str(e, "summary"),
        Start: e.GetProperty("start").Clone(),
        End: e.GetProperty("end").Clone(),
        Location: Str(e, "location"),
        Status: Str(e, "status") ?? "confirmed",
        AttendeeCount: e.TryGetProperty("attendees", out var at) && at.ValueKind == JsonValueKind.Array ? at.GetArrayLength() : 0,
        Organizer: e.TryGetProperty("organizer", out var o) ? FormatOrganizer(o) : null,
        HtmlLink: Str(e, "htmlLink"));

    private static string? FormatOrganizer(JsonElement o)
    {
        var email = Str(o, "email");
        var name = Str(o, "displayName");
        return email is null ? name : name is null || name == email ? email : $"{name} <{email}>";
    }

    private static CalendarInfo ToCalendarInfo(JsonElement c) => new(
        Id: c.GetProperty("id").GetString()!,
        Summary: Str(c, "summary"),
        TimeZone: Str(c, "timeZone"),
        Primary: c.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True,
        AccessRole: Str(c, "accessRole"));

    /// <summary>A wall-clock local time in the configured zone, as an RFC3339 instant.</summary>
    private string Instant(DateTime local) =>
        new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone.Info.GetUtcOffset(local))
            .ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static string? Str(JsonElement e, string property) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A cancelled recurring instance fetched by id may carry only id/status/recurringEventId/originalStartTime
    /// — no top-level start/end. Null stands in rather than throwing.</summary>
    private static JsonElement Time(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) ? v.Clone() : NullElement;

    private static readonly JsonElement NullElement = JsonDocument.Parse("null").RootElement.Clone();
}
