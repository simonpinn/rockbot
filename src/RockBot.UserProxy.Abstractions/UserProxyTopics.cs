namespace RockBot.UserProxy;

/// <summary>
/// Well-known topic names for user proxy messaging.
/// </summary>
public static class UserProxyTopics
{
    public const string UserMessage = "user.message";
    public const string UserResponse = "user.response";
    public const string CancelSession = "user.cancel";
    public const string ClearContext = "user.context.clear";
    public const string ConversationHistoryRequest = "user.history.request";
    public const string ConversationHistoryResponse = "user.history.response";
    public const string UserFeedback = "user.feedback";

    /// <summary>The user's answer to a handed-back MCP question shown as a form (<see cref="McpQuestionAnswer"/>).</summary>
    public const string McpAnswer = "user.mcp.answer";
    public const string AgentInfoRequest = "agent.info.request";
    public const string AgentInfoResponse = "agent.info.response";
    public const string ActiveStatusRequest = "agent.status.request";
    public const string ActiveStatusResponse = "agent.status.response";

    // Saved responses
    public const string SaveResponseRequest = "user.saved.save.request";
    public const string SaveResponseAck = "user.saved.save.ack";
    public const string ListSavedResponsesRequest = "user.saved.list.request";
    public const string ListSavedResponsesResponse = "user.saved.list.response";
    public const string GetSavedResponseRequest = "user.saved.get.request";
    public const string GetSavedResponseResponse = "user.saved.get.response";
    public const string DeleteSavedResponseRequest = "user.saved.delete.request";
    public const string DeleteSavedResponseAck = "user.saved.delete.ack";

    // Inbound attachments — a client hands the agent bytes, the agent writes them to the
    // shared volume and hands back a path reference. The only topic that carries bytes.
    public const string AttachmentUploadRequest = "user.attachment.upload.request";
    public const string AttachmentUploadResponse = "user.attachment.upload.response";

    /// <summary>
    /// Broadcasts every reflex-tool execution (<see cref="ReflexFiredEvent"/>) — deliberately
    /// outside the <c>user.*</c>/<c>agent.*</c> families, since a stimulus-triggered fire has no
    /// owning chat session or agent-info request/response shape. See
    /// <c>design/cognitive-tiers.md</c>, "Visibility".
    /// </summary>
    public const string ReflexFired = "cognition.reflex.fired";

    /// <summary>A Mutating-tier wisp resource cleared validation and needs human sign-off
    /// (<see cref="ReflexApprovalRequestedEvent"/>). No owning chat session, same family as
    /// ReflexFired — see cognitive-tiers.md "Visibility" and design/wisp-risk-tiered-promotion.md.</summary>
    public const string ReflexApprovalRequested = "cognition.reflex.approval.requested";

    /// <summary>A human's decision on a pending reflex approval, published from the Blazor UI's
    /// own outbound path — never from any agent-internal code. Deliberately not session-correlated,
    /// unlike UserFeedback/McpAnswer: the Reflex Activity panel isn't scoped to one chat turn. See
    /// design/wisp-risk-tiered-promotion.md.</summary>
    public const string ReflexApprovalDecision = "user.reflex.approval.decision";

    /// <summary>Starts a full on-demand dream cycle (<see cref="DreamCycleTriggerRequest"/>).</summary>
    public const string DreamCycleTriggerRequest = "cognition.dream.trigger.request";
    public const string DreamCycleTriggerResponse = "cognition.dream.trigger.response";

    /// <summary>Runs the scoped wisp-success/provisional-validation passes on demand (<see cref="WispAnalysisTriggerRequest"/>).</summary>
    public const string WispAnalysisTriggerRequest = "cognition.dream.wispAnalysis.request";
    public const string WispAnalysisTriggerResponse = "cognition.dream.wispAnalysis.response";
}
