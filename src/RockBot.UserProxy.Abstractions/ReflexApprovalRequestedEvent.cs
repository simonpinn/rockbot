namespace RockBot.UserProxy;

/// <summary>
/// Published once when a Mutating-tier wisp resource clears the normal statistical validation
/// bar and is withheld pending an explicit human decision
/// (<see cref="UserProxyTopics.ReflexApprovalRequested"/>). Broadcast exactly once per
/// candidate — the <c>AwaitingApproval</c> transition guard in <c>DreamService</c>'s provisional
/// validation pass prevents a re-broadcast on every later dream cycle while a human hasn't yet
/// acted. See <c>design/wisp-risk-tiered-promotion.md</c>.
/// </summary>
/// <param name="SkillName">The skill the candidate resource is attached to.</param>
/// <param name="Filename">The resource's filename within that skill.</param>
/// <param name="Description">The resource's description, for display in the Reflex Activity panel.</param>
/// <param name="SuccessCount">Distinct-session successes that cleared the validation bar.</param>
/// <param name="RequestedAt">When this approval request was raised.</param>
/// <param name="StepSummaries">
/// One short string per pipeline step, built from the resource's current definition body — e.g.
/// <c>"mcp:calendar-mcp/delete_event"</c> or <c>"llm"</c> — so the human can see what the
/// candidate actually does before approving it. Null/empty when the body couldn't be read or parsed.
/// </param>
public sealed record ReflexApprovalRequestedEvent(
    string SkillName, string Filename, string Description, int SuccessCount, DateTimeOffset RequestedAt,
    IReadOnlyList<string>? StepSummaries = null);
