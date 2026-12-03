using System.Net;
using System.Text.Json;

namespace McpServer.Gmail.Tests;

[TestClass]
public sealed class CalendarToolsTests : GmailServerTestBase
{
    [TestMethod]
    public async Task ListCalendars_ReturnsCalendars()
    {
        Google.Respond = _ => FakeGoogle.Json("""
            {"items":[
                {"id":"primary","summary":"simon@gmail.com","timeZone":"Australia/Sydney","primary":true,"accessRole":"owner"},
                {"id":"en.australian#holiday@group.v.calendar.google.com","summary":"Holidays","timeZone":"Australia/Sydney","accessRole":"reader"}
            ]}
            """);

        var calendars = await CallOkAsync("list_calendars", new() { ["account"] = "personal" });

        Assert.AreEqual(2, calendars.GetArrayLength());
        Assert.AreEqual("primary", calendars[0].GetProperty("id").GetString());
        Assert.IsTrue(calendars[0].GetProperty("primary").GetBoolean());
        Assert.IsFalse(calendars[1].GetProperty("primary").GetBoolean());
        Assert.AreEqual("/calendar/v3/users/me/calendarList", Google.Calendar.Single().Path);
    }

    [TestMethod]
    public async Task ListCalendars_InsufficientScope_ExplainsReconsent()
    {
        Google.Respond = _ => FakeGoogle.Json("""{"error":{"message":"Insufficient Permission"}}""", HttpStatusCode.Forbidden);

        var error = await CallErrorAsync("list_calendars", new() { ["account"] = "work" });

        StringAssert.Contains(error, "Insufficient Permission");
        StringAssert.Contains(error, "deploy/gmail/setup.sh --account work --reconsent");
    }

    [TestMethod]
    public async Task ListCalendars_ApiNotEnabled_HintsAtEnablingCalendarApi()
    {
        Google.Respond = _ => FakeGoogle.Json(
            """{"error":{"message":"Google Calendar API has not been used in project 123456 before or it is disabled"}}""",
            HttpStatusCode.Forbidden);

        var error = await CallErrorAsync("list_calendars", new() { ["account"] = "work" });

        StringAssert.Contains(error, "has not been used");
        StringAssert.Contains(error, "enable");
        StringAssert.Contains(error, "Calendar API");
    }

    [TestMethod]
    public async Task ListEvents_ExpandsRecurrenceAndFiltersCancelledAndDeclined()
    {
        Google.Respond = _ => FakeGoogle.Json("""
            {"items":[
                {"id":"e1","summary":"Standup","status":"confirmed",
                 "start":{"dateTime":"2026-12-01T09:00:00+11:00","timeZone":"Australia/Sydney"},
                 "end":{"dateTime":"2026-12-01T09:15:00+11:00","timeZone":"Australia/Sydney"},
                 "attendees":[{"email":"simon@gmail.com","self":true,"responseStatus":"accepted"}],
                 "organizer":{"email":"simon@gmail.com"},"htmlLink":"https://calendar.google.com/e1"},
                {"id":"e2","summary":"Cancelled thing","status":"cancelled",
                 "start":{"dateTime":"2026-12-01T10:00:00+11:00"},"end":{"dateTime":"2026-12-01T10:30:00+11:00"}},
                {"id":"e3","summary":"Declined thing","status":"confirmed",
                 "start":{"dateTime":"2026-12-01T11:00:00+11:00"},"end":{"dateTime":"2026-12-01T11:30:00+11:00"},
                 "attendees":[{"email":"simon@gmail.com","self":true,"responseStatus":"declined"}]},
                {"id":"e4","summary":"Solo note","status":"confirmed",
                 "start":{"date":"2026-12-02"},"end":{"date":"2026-12-03"}}
            ],"nextPageToken":"page-2"}
            """);

        var page = await CallOkAsync("list_events", new() { ["account"] = "personal", ["time_min"] = "2026-12-01T00:00", ["time_max"] = "2026-12-02T00:00" });

        var events = page.GetProperty("events");
        CollectionAssert.AreEqual(new[] { "e1", "e4" }, events.EnumerateArray().Select(e => e.GetProperty("id").GetString()).ToArray());
        Assert.AreEqual("2026-12-02", events[1].GetProperty("start").GetProperty("date").GetString());
        Assert.AreEqual(1, events[0].GetProperty("attendeeCount").GetInt32());
        Assert.AreEqual("page-2", page.GetProperty("nextPageToken").GetString());
        var query = Google.Calendar.Single().Query;
        StringAssert.Contains(query, "singleEvents=true");
        StringAssert.Contains(query, "orderBy=startTime");
        StringAssert.Contains(query, "timeMin=2026-12-01T00:00:00+11:00");
    }

    [TestMethod]
    public async Task ListEvents_DefaultsToTodayThroughSevenDaysInConfiguredZone()
    {
        Google.Respond = _ => FakeGoogle.Json("""{"items":[]}""");

        await CallOkAsync("list_events", new() { ["account"] = "personal" });

        var query = Google.Calendar.Single().Query;
        StringAssert.Contains(query, "timeMin=2026-12-01T00:00:00+11:00");
        StringAssert.Contains(query, "timeMax=2026-12-08T00:00:00+11:00");
    }

    [TestMethod]
    public async Task ListEvents_TimeMinWithUtcOffset_ConvertsToConfiguredZone()
    {
        Google.Respond = _ => FakeGoogle.Json("""{"items":[]}""");

        await CallOkAsync("list_events", new() { ["account"] = "personal", ["time_min"] = "2026-12-01T00:00:00Z", ["time_max"] = "2026-12-02T00:00" });

        StringAssert.Contains(Google.Calendar.Single().Query, "timeMin=2026-12-01T11:00:00+11:00");
    }

    [TestMethod]
    public async Task ListEvents_CalendarIdWithSpecialCharacters_IsEscaped()
    {
        Google.Respond = _ => FakeGoogle.Json("""{"items":[]}""");

        await CallOkAsync("list_events", new()
        {
            ["account"] = "personal", ["calendar_id"] = "en.australian#holiday@group.v.calendar.google.com",
            ["time_min"] = "2026-12-01T00:00", ["time_max"] = "2026-12-02T00:00"
        });

        StringAssert.Contains(Uri.UnescapeDataString(Google.Calendar.Single().Path), "/calendars/en.australian#holiday@group.v.calendar.google.com/events");
    }

    [TestMethod]
    public async Task ListEvents_UnknownAccount_IsErrorWithoutCallingGoogle()
    {
        StringAssert.Contains(await CallErrorAsync("list_events", new() { ["account"] = "other" }), "configured accounts: personal, work");
        Assert.AreEqual(0, Google.Requests.Count);
    }

    [TestMethod]
    public async Task GetEvent_ReturnsFullDetailIncludingConferenceLink()
    {
        Google.Respond = _ => FakeGoogle.Json("""
            {"id":"e1","summary":"Planning","description":"Agenda: budget","location":"Room 4","status":"confirmed",
             "start":{"dateTime":"2026-12-01T09:00:00+11:00"},"end":{"dateTime":"2026-12-01T10:00:00+11:00"},
             "organizer":{"email":"alice@example.com","displayName":"Alice"},
             "attendees":[{"email":"simon@gmail.com","responseStatus":"accepted"},{"email":"bob@example.com","responseStatus":"needsAction"}],
             "htmlLink":"https://calendar.google.com/e1","hangoutLink":"https://meet.google.com/abc-defg-hij"}
            """);

        var e = await CallOkAsync("get_event", new() { ["account"] = "personal", ["event_id"] = "e1" });

        Assert.AreEqual("Agenda: budget", e.GetProperty("description").GetString());
        Assert.AreEqual("Alice <alice@example.com>", e.GetProperty("organizer").GetString());
        Assert.AreEqual("https://meet.google.com/abc-defg-hij", e.GetProperty("conferenceLink").GetString());
        var attendees = e.GetProperty("attendees");
        Assert.AreEqual("bob@example.com", attendees[1].GetProperty("email").GetString());
        Assert.AreEqual("needsAction", attendees[1].GetProperty("responseStatus").GetString());
        Assert.AreEqual("/calendar/v3/calendars/primary/events/e1", Google.Calendar.Single().Path);
    }

    [TestMethod]
    public async Task GetEvent_AllDay_PassesThroughDateShape()
    {
        Google.Respond = _ => FakeGoogle.Json("""
            {"id":"e2","summary":"Public holiday","status":"confirmed","start":{"date":"2026-12-25"},"end":{"date":"2026-12-26"}}
            """);

        var e = await CallOkAsync("get_event", new() { ["account"] = "personal", ["event_id"] = "e2" });

        Assert.AreEqual("2026-12-25", e.GetProperty("start").GetProperty("date").GetString());
        Assert.IsFalse(e.GetProperty("start").TryGetProperty("dateTime", out _));
    }

    [TestMethod]
    public async Task GetEvent_CancelledRecurringInstance_ReturnsWithoutCrashing()
    {
        Google.Respond = _ => FakeGoogle.Json("""
            {"id":"e3_20261201T090000Z","status":"cancelled","recurringEventId":"e3",
             "originalStartTime":{"dateTime":"2026-12-01T09:00:00+11:00","timeZone":"Australia/Sydney"}}
            """);

        var e = await CallOkAsync("get_event", new() { ["account"] = "personal", ["event_id"] = "e3_20261201T090000Z" });

        Assert.AreEqual("cancelled", e.GetProperty("status").GetString());
        Assert.AreEqual(JsonValueKind.Null, e.GetProperty("start").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, e.GetProperty("end").ValueKind);
    }

    [TestMethod]
    [DataRow("event_id", "../x")]
    public async Task GetEvent_BadId_IsErrorWithoutCallingGoogle(string arg, string value)
    {
        StringAssert.Contains(await CallErrorAsync("get_event", new() { ["account"] = "personal", [arg] = value }), "invalid");
        Assert.AreEqual(0, Google.Requests.Count);
    }
}
