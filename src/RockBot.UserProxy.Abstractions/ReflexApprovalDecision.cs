namespace RockBot.UserProxy;

/// <summary>
/// A human's approve/reject decision on a Mutating-tier wisp resource awaiting sign-off
/// (<see cref="ReflexApprovalRequestedEvent"/>), published on
/// <see cref="UserProxyTopics.ReflexApprovalDecision"/>. See <c>design/wisp-risk-tiered-promotion.md</c>.
/// </summary>
public sealed record ReflexApprovalDecision(string SkillName, string Filename, bool Approved);
