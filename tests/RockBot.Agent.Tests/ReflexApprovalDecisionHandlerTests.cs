using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using RockBot.UserProxy;

namespace RockBot.Agent.Tests;

[TestClass]
public class ReflexApprovalDecisionHandlerTests
{
    private const string SkillName = "calendar/scan";
    private const string Filename = "fanout.json";

    private static async Task<StubSkillStore> SeedProvisionalAwaitingApprovalResourceAsync()
    {
        var skillStore = new StubSkillStore();
        await skillStore.SaveAsync(new Skill(SkillName, "Scan", "# Scan", DateTimeOffset.UtcNow));
        await skillStore.AttachResourceAsync(
            SkillName,
            new SkillResourceInput(Filename, SkillResourceType.Wisp, "Fan out calendar scan", "{}", Provisional: true),
            manifestEntry: new SkillResource(
                Filename,
                SkillResourceType.Wisp,
                "Fan out calendar scan",
                Provisional: true,
                CreatedAt: DateTimeOffset.UtcNow,
                AwaitingApproval: true));
        return skillStore;
    }

    [TestMethod]
    public async Task HandleAsync_Approved_FlipsProvisionalFalseAndTagsPromotedBy()
    {
        var skillStore = await SeedProvisionalAwaitingApprovalResourceAsync();
        var handler = new ReflexApprovalDecisionHandler(skillStore, NullLogger<ReflexApprovalDecisionHandler>.Instance);

        await handler.HandleAsync(new ReflexApprovalDecision(SkillName, Filename, Approved: true), context: default!);

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsFalse(entry.Provisional);
        Assert.IsFalse(entry.AwaitingApproval);
        Assert.AreEqual("human-approval", entry.PromotedBy);
    }

    [TestMethod]
    public async Task HandleAsync_Rejected_RemovesResource()
    {
        var skillStore = await SeedProvisionalAwaitingApprovalResourceAsync();
        var handler = new ReflexApprovalDecisionHandler(skillStore, NullLogger<ReflexApprovalDecisionHandler>.Instance);

        await handler.HandleAsync(new ReflexApprovalDecision(SkillName, Filename, Approved: false), context: default!);

        var skill = await skillStore.GetAsync(SkillName);
        Assert.IsTrue(skill!.Manifest is null || skill.Manifest.All(r => r.Filename != Filename));
    }

    [TestMethod]
    public async Task HandleAsync_ResourceAlreadyGone_DoesNotThrow()
    {
        // No matching skill/resource at all — a stale UI click after the resource was already
        // resolved another way (Review Focus). The handler must treat this as a normal,
        // non-exceptional outcome: log and return.
        var skillStore = new StubSkillStore();
        var handler = new ReflexApprovalDecisionHandler(skillStore, NullLogger<ReflexApprovalDecisionHandler>.Instance);

        await handler.HandleAsync(new ReflexApprovalDecision(SkillName, Filename, Approved: true), context: default!);

        // Reaching this line without an exception is the assertion; there is nothing else
        // to observe since no resource (and no skill) ever existed.
        Assert.IsNull(await skillStore.GetAsync(SkillName));
    }

    [TestMethod]
    public async Task HandleAsync_SkillExistsButResourceAlreadyRemoved_DoesNotThrow()
    {
        // Same stale-click family, but the skill itself is still there and some other resource
        // path (e.g. the failure-threshold sweep) already removed the one named in the decision.
        var skillStore = new StubSkillStore();
        await skillStore.SaveAsync(new Skill(SkillName, "Scan", "# Scan", DateTimeOffset.UtcNow));
        var handler = new ReflexApprovalDecisionHandler(skillStore, NullLogger<ReflexApprovalDecisionHandler>.Instance);

        await handler.HandleAsync(new ReflexApprovalDecision(SkillName, Filename, Approved: false), context: default!);

        Assert.IsNull((await skillStore.GetAsync(SkillName))!.Manifest);
    }
}
