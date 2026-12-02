using Microsoft.Extensions.Options;

namespace McpServer.Gmail.Services;

/// <summary>The configured <see cref="GmailOptions.TimeZone"/>, resolved once, for the Calendar tools.</summary>
public sealed class GmailTimeZone(IOptions<GmailOptions> options, TimeProvider time)
{
    public TimeZoneInfo Info { get; } = TimeZoneInfo.FindSystemTimeZoneById(options.Value.TimeZone);

    public string Name => options.Value.TimeZone;

    public DateTime Now => TimeZoneInfo.ConvertTime(time.GetUtcNow(), Info).DateTime;
}
