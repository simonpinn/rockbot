using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ModelContextProtocol;

namespace McpServer.Gmail.Services;

/// <summary>
/// Google Calendar REST transport. Unlike <see cref="GmailApi"/>, paths are not implicitly under
/// <c>users/me</c> — Calendar's own resources (<c>calendars/{id}/events</c>) aren't, so each call site
/// writes its full relative path.
/// </summary>
public sealed class CalendarApi(HttpClient http, GoogleTokens tokens, GmailApi gmail)
{
    public async Task<JsonDocument> GetAsync(string account, string relativeUri, CancellationToken ct)
    {
        var a = gmail.Account(account);

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, relativeUri);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(a, forceRefresh: attempt > 0, ct));

            using var response = await http.SendAsync(request, ct);
            var content = await response.Content.ReadAsStringAsync(ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                continue;   // The cached token may have been revoked early; refresh once.
            if (!response.IsSuccessStatusCode)
                throw new McpException(Describe(account, response.StatusCode, content));
            return JsonDocument.Parse(content);
        }
    }

    private static string Describe(string account, HttpStatusCode status, string content)
    {
        var detail = "";
        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object)
                detail = e.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
        }

        var hint = status switch
        {
            HttpStatusCode.Forbidden when detail.Contains("insufficient", StringComparison.OrdinalIgnoreCase) =>
                $" This account hasn't granted Calendar access yet; run deploy/gmail/setup.sh --account {account} --reconsent.",
            HttpStatusCode.Forbidden when detail.Contains("has not been used", StringComparison.OrdinalIgnoreCase)
                || detail.Contains("it is disabled", StringComparison.OrdinalIgnoreCase) =>
                " The Cloud project behind this client hasn't enabled the Calendar API; enable it in the Cloud console (see deploy/gmail/README.md step 1.2).",
            HttpStatusCode.Forbidden => " The account didn't grant the needed permission, or its Workspace admin blocks the app; see deploy/gmail/README.md.",
            HttpStatusCode.NotFound => " The calendar or event was not found.",
            HttpStatusCode.TooManyRequests => " Google is rate-limiting this account; try again shortly.",
            _ => ""
        };
        return $"Google Calendar returned {(int)status} for account '{account}'{(detail.Length == 0 ? "" : $" ({detail})")}.{hint}";
    }
}
