# Read-only Google Calendar tools in gmail-mcp

## Intent

`gmail-mcp` (`src/McpServer.Gmail`) currently gives RockBot read + draft
access to one or more Gmail accounts. The same connected Google accounts
also have calendars RockBot can't see. This adds read-only Calendar
access to the same server, for the same accounts, so RockBot can answer
questions about a user's schedule.

## Goals

- `list_calendars`, `list_events` (time range + optional text search),
  `get_event` — all read-only, for any already-connected account.
- Reuse the existing accounts, OAuth client, and token refresh — no new
  credentials to manage, no new server to deploy.

## Non-goals

- No create/update/delete event tools. The user explicitly chose
  read-only for this round; write access is a separate future ask.
- No `free_busy` tool in this round (see Approaches/builder notes) —
  `list_events` already gives enough to answer "what's on my
  calendar" / "am I free then" questions; free/busy can be added later
  without any scope or consent change, since it's covered by the same
  `calendar.readonly` scope.
- No new standalone `calendar-mcp` service.

## Anti-goals

- Must not gain incidental write capability. No code path calls
  Calendar's `insert`/`update`/`patch`/`delete` endpoints. Every new
  tool is annotated `ReadOnly = true`, mirroring how `GmailTools`
  marks its read tools today.

## Constraints

- Google refresh tokens are scoped to what was consented to at
  issue time. Existing accounts' tokens don't include Calendar scope;
  each connected account needs one `deploy/gmail/setup.sh --account
  NAME --reconsent` run after this ships.
- The Google Cloud project behind the OAuth client needs the Google
  Calendar API enabled (alongside the Gmail API).
- Event content (title, description, location, attendee names) is
  partly controlled by other people (an external organizer or
  attendee), the same way email content is untrusted input. Tool
  descriptions must say so, matching `GmailTools`' `UntrustedNote`.
- `deploy/gmail/README.md` section 3 (Workspace accounts run by
  someone else) currently tells an admin to set the app's access to
  "Trusted (or Limited with Gmail allowed)" — naming Gmail
  specifically. Since that wording already implies Google's "Limited"
  control can be scoped by API/scope rather than being all-or-nothing
  for the app, the same section must be extended to also name Calendar
  (e.g. "Limited with Gmail and Calendar allowed"), so an admin who
  scoped access narrowly before this change doesn't leave Calendar
  blocked after a user reconsents. This is a documentation update,
  not a behavior change in code.

## Approaches considered

1. **Extend `gmail-mcp`** with a Calendar REST client and tools in the
   same project/container, reusing `GmailOptions.Accounts` and
   `GoogleTokens`. One re-consent per account adds the scope.
2. **A new standalone `calendar-mcp` service**, mirroring how
   `slack-mcp` sits beside `gmail-mcp` — own OAuth client, own
   `setup.sh`/`teardown.sh`, own docker-compose service, own refresh
   tokens, even though it's the same Google identity.

Chosen: **1**. Slack is a separate server because it's a genuinely
different account/identity than Gmail. Calendar isn't — it's the same
Google account. Option 2 would mean connecting every account twice
(a second full OAuth client/consent flow) for no real isolation
benefit. Decided with the user; not open for re-litigation.

## The how, as decided

- No new NuGet dependency. Calendar access is hand-rolled REST +
  `System.Text.Json`, mirroring `GmailApi`/`GmailClient` exactly
  (not the official `Google.Apis.Calendar.v3` client library), for
  the same reason Gmail doesn't use `Google.Apis.Gmail.v1`: it keeps
  the dependency footprint and JSON-shape control consistent across
  both.
- No renaming. `GmailOptions` (section name `Gmail`, `Accounts`,
  `ClientId`/`ClientSecret`, `TimeZone`, `MaxBodyChars`) is reused
  as-is for Calendar's credentials and formatting — it's the same
  Google OAuth client and the same per-account refresh tokens. The
  deploy profile (`gmail`), env var prefix (`GMAIL_`), docker service
  name (`gmail-mcp`), and the MCP server registration name (`gmail`)
  all stay unchanged. This is still "the gmail-mcp server"; it now
  also serves Calendar.
- `deploy/gmail/setup.sh`: `SCOPES` gains
  `https://www.googleapis.com/auth/calendar.readonly`; the
  granted-scope check after consent is extended to require it too.
  `--reconsent` re-requests the full scope list (it already does;
  no change to that mechanic).
- `deploy/gmail/README.md`: step 1 gains "enable the Google Calendar
  API" and the `calendar.readonly` scope in the consent screen's data
  access list; a new note tells anyone upgrading from a mail-only
  deployment to run `--reconsent` once per account; the tools table
  gains the three new read tools.
- `GmailApi.Describe()`'s 403 hint is extended: when the error looks
  like a missing-scope problem, it should point at
  `setup.sh --account NAME --reconsent`, the same way the existing
  `invalid_grant` hint in `GoogleTokens` does today.

## Tool surface

- `list_calendars(account)` — the calendars visible to the account.
  Returns `[{ id, summary, timeZone, primary, accessRole }]`.
- `list_events(account, calendar_id = "primary", time_min, time_max, query?, top = 10, page_token?)`
  — events in `[time_min, time_max)`, recurring instances expanded,
  soonest first. Returns the same page shape Gmail's list tools use:
  `{ events: [{ id, summary, start, end, location, status, attendeeCount, organizer, htmlLink }], nextPageToken }`.
  - **Filters out** cancelled events and events the account declined
    (attendee `responseStatus: declined`) — these aren't really "on
    the schedule," and the goal here is a direct answer to "what's on
    my calendar." `status` still reports the surviving distinction
    that matters (`confirmed` vs `tentative`). This is a deliberate
    choice against the only other precedent for this exact problem in
    the codebase — `McpServer.Graph`'s `list_events`/`find_free_time`,
    which returns every event with `isCancelled`/`myResponse`/`showAs`
    raw and leaves filtering to a separate, purpose-built free-time
    tool. Flagged to the user as an inconsistency with that precedent;
    confirmed as the intended behavior anyway, not an oversight.
  - `start`/`end` pass through Calendar's own shape unchanged: either
    `{ date }` (a bare civil date, for all-day events — holidays,
    OOO, birthdays) or `{ dateTime, timeZone }` (an instant). Calendar
    represents all-day events with no instant at all, so collapsing
    both to one representation (the way `GmailClient.FormatInternalDate`
    converts a message's single instant into `Gmail:TimeZone`) would
    lose information and risks off-by-one-day bugs at range
    boundaries.
  - `time_min`/`time_max` accept the same convention Graph's calendar
    tools already use (`TimesNote` in `McpServer.Graph/Tools/CalendarTools.cs`):
    a bare wall-clock value (e.g. `2026-12-01T00:00`) is interpreted in
    `Gmail:TimeZone`; a value with an explicit offset or trailing `Z`
    is converted. Internally this becomes the RFC3339 instant the
    Calendar API requires — that conversion is this tool's job, not
    the agent's. When omitted, they default to now through +7 days in
    `Gmail:TimeZone`.
- `get_event(account, calendar_id = "primary", event_id)` — full
  detail: `{ id, summary, description, location, start, end, status,
  organizer, attendees: [{ email, responseStatus }], htmlLink,
  conferenceLink }`.

All three carry the same "untrusted content" note Gmail's reads do,
and are annotated read-only.

## Tests

Follow the existing `McpServer.Gmail.Tests` convention exactly: the
real server hosted in-process via `WebApplicationFactory<Program>`,
driven through an actual `McpClient`, against the existing
`FakeGoogle` fake `HttpMessageHandler` (extended to answer Calendar
API paths too, alongside its current Gmail/token handling). This
project doesn't use Rocks for this test suite today — it's a
full-pipeline integration test against a fake Google, which is the
deliberate, already-established pattern here, not an oversight to
correct.

## What's left to the builder

- Exact JSON field names/shapes beyond what's specified above, as
  long as they follow the existing `MessageSummary`/`SummaryPage`
  style (records, camelCase via `System.Text.Json`).
- Whether `list_events` needs its own small options record or can
  reuse primitives throughout, matching whichever is more consistent
  with `GmailClient`'s existing style.
- Exact wording of tool `[Description]` text and error messages,
  matching `GmailTools`' existing voice.
