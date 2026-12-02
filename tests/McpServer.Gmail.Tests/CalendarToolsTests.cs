using System.Net;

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
}
