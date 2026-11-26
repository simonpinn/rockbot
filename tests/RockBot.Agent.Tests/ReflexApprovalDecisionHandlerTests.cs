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
    [DataRow(true)]
    [DataRow(false)]
    public async Task HandleAsync_ResourceNoLongerAwaitingApproval_DoesNothing(bool approved)
    {
        // A stale UI card: the resource under this filename is no longer pending (its body was
        // replaced by the repair loop, or it was already resolved). Approving must not put an
        // unvalidated body live; rejecting must not delete a live reflex.
        var inner = new StubSkillStore();
        await inner.SaveAsync(new Skill(SkillName, "Scan", "# Scan", DateTimeOffset.UtcNow));
        await inner.AttachResourceAsync(
            SkillName,
            new SkillResourceInput(Filename, SkillResourceType.Wisp, "Fan out calendar scan", "{}", Provisional: true),
            manifestEntry: new SkillResource(
                Filename, SkillResourceType.Wisp, "Fan out calendar scan",
                Provisional: true, CreatedAt: DateTimeOffset.UtcNow, AwaitingApproval: false));
        var skillStore = new CallCountingSkillStore(inner);
        var handler = new ReflexApprovalDecisionHandler(skillStore, NullLogger<ReflexApprovalDecisionHandler>.Instance);

        await handler.HandleAsync(new ReflexApprovalDecision(SkillName, Filename, Approved: approved), context: default!);

        Assert.AreEqual(0, skillStore.UpdateCalls, "no metadata update for a no-longer-pending resource");
        Assert.AreEqual(0, skillStore.RemoveCalls, "no removal for a no-longer-pending resource");
        var entry = (await inner.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsTrue(entry.Provisional);
        Assert.IsNull(entry.PromotedBy);
    }

    /// <summary>Delegates to an inner store, counting the mutating calls the handler may make.</summary>
    private sealed class CallCountingSkillStore(ISkillStore inner) : ISkillStore
    {
        public int UpdateCalls { get; private set; }
        public int RemoveCalls { get; private set; }

        public Task SaveAsync(Skill skill) => inner.SaveAsync(skill);
        public Task<Skill?> GetAsync(string name) => inner.GetAsync(name);
        public Task<IReadOnlyList<Skill>> ListAsync() => inner.ListAsync();
        public Task DeleteAsync(string name) => inner.DeleteAsync(name);
        public Task<IReadOnlyList<Skill>> SearchAsync(
            string query, int maxResults, CancellationToken cancellationToken = default, float[]? queryEmbedding = null) =>
            inner.SearchAsync(query, maxResults, cancellationToken, queryEmbedding);

        public Task<bool> UpdateResourceMetadataAsync(string skillName, SkillResource updated)
        {
            UpdateCalls++;
            return inner.UpdateResourceMetadataAsync(skillName, updated);
        }

        public Task<bool> RemoveResourceAsync(string skillName, string filename)
        {
            RemoveCalls++;
            return inner.RemoveResourceAsync(skillName, filename);
        }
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
