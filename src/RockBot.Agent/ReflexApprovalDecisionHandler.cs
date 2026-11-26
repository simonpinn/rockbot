using Microsoft.Extensions.Logging;
using RockBot.Host;
using RockBot.UserProxy;

namespace RockBot.Agent;

/// <summary>
/// Handles <see cref="ReflexApprovalDecision"/> messages published from the Blazor UI's Reflex
/// Activity panel when a human clicks Approve/Reject on a Mutating-tier wisp candidate awaiting
/// sign-off.
///
/// <list type="bullet">
///   <item><b>Approved:</b> flips the resource live — <c>Provisional=false</c>,
///   <c>AwaitingApproval=false</c>, tagged <see cref="SkillResource.PromotedBy"/> =
///   "human-approval" — so the next <c>ReflexToolCatalog</c> reconciliation registers it as a
///   callable reflex tool.</item>
///   <item><b>Rejected:</b> removes the resource entirely.</item>
/// </list>
///
/// The Blazor panel's pending-approval list is not guaranteed to stay in sync with backend state
/// (a resource can be removed by an unrelated failure-threshold path, or a double-click can send
/// two decisions), so "no matching resource" is treated as a normal, expected outcome — logged
/// and returned, never thrown. See design/wisp-risk-tiered-promotion.md.
/// </summary>
internal sealed class ReflexApprovalDecisionHandler(
    ISkillStore skillStore, ILogger<ReflexApprovalDecisionHandler> logger) : IMessageHandler<ReflexApprovalDecision>
{
    public async Task HandleAsync(ReflexApprovalDecision message, MessageHandlerContext context)
    {
        var skill = await skillStore.GetAsync(message.SkillName);
        var resource = skill?.Manifest?.FirstOrDefault(r => r.Filename == message.Filename);
        if (resource is null)
        {
            logger.LogInformation("Reflex approval decision for {Skill}/{File} but no matching resource exists — already resolved?",
                message.SkillName, message.Filename);
            return;
        }

        // A stale card can outlive the state it was raised for: the body may have been replaced
        // (repair loop) or the candidate resolved elsewhere. Acting anyway would put an
        // unvalidated body live, or delete a live reflex — so only act while still pending.
        if (!resource.AwaitingApproval)
        {
            logger.LogInformation(
                "Reflex approval decision for {Skill}/{File} but it's no longer AwaitingApproval — already resolved or superseded?",
                message.SkillName, message.Filename);
            return;
        }

        if (message.Approved)
        {
            var approved = resource with { Provisional = false, AwaitingApproval = false, PromotedBy = "human-approval" };
            await skillStore.UpdateResourceMetadataAsync(message.SkillName, approved);
            logger.LogInformation("Approved reflex candidate {Skill}/{File} by human decision", message.SkillName, message.Filename);
        }
        else
        {
            await skillStore.RemoveResourceAsync(message.SkillName, message.Filename);
            logger.LogInformation("Rejected reflex candidate {Skill}/{File} by human decision", message.SkillName, message.Filename);
        }
    }
}
