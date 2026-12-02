using System.Text.Json;

namespace McpServer.Gmail.Services;

public sealed record CalendarInfo(string Id, string? Summary, string? TimeZone, bool Primary, string? AccessRole);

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

    private static CalendarInfo ToCalendarInfo(JsonElement c) => new(
        Id: c.GetProperty("id").GetString()!,
        Summary: Str(c, "summary"),
        TimeZone: Str(c, "timeZone"),
        Primary: c.TryGetProperty("primary", out var p) && p.ValueKind == JsonValueKind.True,
        AccessRole: Str(c, "accessRole"));

    private static string? Str(JsonElement e, string property) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
