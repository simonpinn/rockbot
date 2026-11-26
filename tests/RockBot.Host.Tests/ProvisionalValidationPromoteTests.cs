using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Messaging;
using RockBot.Tools;
using RockBot.UserProxy;

namespace RockBot.Host.Tests;

/// <summary>
/// The tier-aware branch of <c>RunProvisionalValidationPassAsync</c>'s <c>Promote</c> case
/// (wisp-risk-tiered-promotion): a ReadOnly-tier (or legacy null-tier) resource still flips
/// straight to live, but a Mutating-tier resource is withheld behind
/// <see cref="SkillResource.AwaitingApproval"/> and a one-time broadcast instead.
///
/// <c>RunProvisionalValidationPassAsync</c> is a private instance method with no static seam
/// (unlike <c>DecideProvisionalAction</c>, which <c>ProvisionalValidationPassTests</c> already
/// covers) — it is driven here through <see cref="IDreamCycleTrigger.TriggerWispAnalysisAsync"/>,
/// the same "smallest possible DreamService construction" approach
/// <c>DreamServiceTriggerTests.CreateService</c> already uses for this exact entry point. The
/// wisp-success-analysis half of that trigger is disabled (<c>WispSuccessAnalysisEnabled = false</c>)
/// so only the provisional-validation pass this task changes actually runs.
/// </summary>
[TestClass]
public class ProvisionalValidationPromoteTests
{
    private static readonly LlmCostEstimator SharedCostEstimator = new(
        Options.Create(new LlmPricingOptions { ConfigPath = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.json") }),
        NullLogger<LlmCostEstimator>.Instance);

    private static readonly AgentIdentity Agent = new("test-agent");
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private const string SkillName = "calendar/scan";
    private const string Filename = "fanout.json";
    private const string Hash = "h-abc";

    private static SkillResource ProvisionalResource(WispRiskTier? tier, bool awaitingApproval = false) =>
        new(Filename, SkillResourceType.Wisp, "Per-account fan-out",
            Provisional: true,
            CreatedAt: Now.AddDays(-1),
            DefinitionHash: Hash,
            RiskTier: tier,
            AwaitingApproval: awaitingApproval);

    private static List<WispExecutionRecord> ThreeDistinctSessionSuccesses() =>
    [
        SuccessRecord("s1", Now.AddHours(-3)),
        SuccessRecord("s2", Now.AddHours(-2)),
        SuccessRecord("s3", Now.AddHours(-1)),
    ];

    private static WispExecutionRecord SuccessRecord(string sessionId, DateTimeOffset at) => new()
    {
        WispId = Guid.NewGuid().ToString("N")[..8],
        Description = "x",
        DefinitionHash = Hash,
        Succeeded = true,
        StepCount = 1,
        StepsCompleted = 1,
        DurationMs = 5,
        Timestamp = at,
        SessionId = sessionId,
    };

    private static DreamService CreateService(
        FakeSkillStoreForPromoteTests skillStore,
        IWispExecutionLog wispLog,
        IMessagePublisher? publisher = null,
        AgentIdentity? agentIdentity = null) =>
        new(
            new EmptyLongTermMemory(),
            [skillStore],
            new UnusedLlmClient(),
            SharedCostEstimator,
            new AlwaysFreeWorkSerializer(),
            new StubActivityMonitor(),
            new AgentClock(
                new ConfigurationBuilder().Build(),
                Options.Create(new AgentProfileOptions()),
                NullLogger<AgentClock>.Instance),
            Options.Create(new DreamOptions { Enabled = true, WispSuccessAnalysisEnabled = false }),
            Options.Create(new AgentProfileOptions()),
            NullLogger<DreamService>.Instance,
            wispExecutionLog: wispLog,
            publisher: publisher,
            agentIdentity: agentIdentity);

    [TestMethod]
    public async Task Promote_ReadOnlyTier_FlipsProvisionalFalse_NoBroadcast()
    {
        var skillStore = new FakeSkillStoreForPromoteTests();
        skillStore.Seed(new Skill(
            SkillName, "Scan", "# Scan", Now.AddDays(-5),
            Manifest: [ProvisionalResource(WispRiskTier.ReadOnly)]));
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent);

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsFalse(entry.Provisional, "a ReadOnly-tier resource clearing the bar validates immediately");
        Assert.IsFalse(entry.AwaitingApproval);
        Assert.AreEqual(0, publisher.Published.Count, "no approval broadcast for a ReadOnly-tier resource");
    }

    [TestMethod]
    public async Task Promote_MutatingTier_SetsAwaitingApprovalTrue_PublishesOnce()
    {
        var skillStore = new FakeSkillStoreForPromoteTests();
        skillStore.Seed(new Skill(
            SkillName, "Scan", "# Scan", Now.AddDays(-5),
            Manifest: [ProvisionalResource(WispRiskTier.Mutating)]));
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent);

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsTrue(entry.Provisional, "a Mutating-tier resource must never land live purely on the statistical bar");
        Assert.IsTrue(entry.AwaitingApproval);

        var (topic, evt) = publisher.Published.Single();
        Assert.AreEqual($"{UserProxyTopics.ReflexApprovalRequested}.{Agent.Name}", topic);
        Assert.AreEqual(SkillName, evt.SkillName);
        Assert.AreEqual(Filename, evt.Filename);
        Assert.AreEqual(3, evt.SuccessCount);
    }

    [TestMethod]
    public async Task Promote_MutatingTierAlreadyAwaitingApproval_DoesNotRePublish()
    {
        // Simulates two 12-hour dream cycles against the same still-unapproved candidate: the
        // first cycle performs the false -> true transition and publishes once; the second cycle
        // (the human still hasn't acted) must be a complete no-op for this resource — this is the
        // transition guard, the single most important behavior in this task.
        var skillStore = new FakeSkillStoreForPromoteTests();
        skillStore.Seed(new Skill(
            SkillName, "Scan", "# Scan", Now.AddDays(-5),
            Manifest: [ProvisionalResource(WispRiskTier.Mutating)]));
        var publisher = new RecordingPublisher();
        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent);
        var trigger = (IDreamCycleTrigger)service;

        await trigger.TriggerWispAnalysisAsync();
        Assert.AreEqual(1, publisher.Published.Count, "first cycle: false -> true transition publishes once");

        await trigger.TriggerWispAnalysisAsync();

        Assert.AreEqual(1, publisher.Published.Count,
            "second cycle must not re-decide or re-broadcast an already-awaiting-approval resource");
        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsTrue(entry.Provisional);
        Assert.IsTrue(entry.AwaitingApproval);
    }

    [TestMethod]
    public async Task Promote_NullRiskTier_BehavesLikeReadOnly()
    {
        // A pre-existing resource captured before RiskTier existed (legacy, null) must validate
        // exactly as ReadOnly does, never routed into AwaitingApproval.
        var skillStore = new FakeSkillStoreForPromoteTests();
        skillStore.Seed(new Skill(
            SkillName, "Scan", "# Scan", Now.AddDays(-5),
            Manifest: [ProvisionalResource(tier: null)]));
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent);

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsFalse(entry.Provisional, "legacy null RiskTier must validate exactly like ReadOnly");
        Assert.IsFalse(entry.AwaitingApproval);
        Assert.AreEqual(0, publisher.Published.Count);
    }

    // ── Fakes (local equivalents — RockBot.Host.Tests fakes are internal and can't be shared
    // across test files any more than across projects; mirrors DreamServiceTriggerTests' and
    // DreamServiceWispSuccessTests' own local copies) ──────────────────────────────────────

    private sealed class FakeSkillStoreForPromoteTests : ISkillStore
    {
        private readonly Dictionary<string, Skill> _skills = new(StringComparer.OrdinalIgnoreCase);

        public void Seed(Skill skill) => _skills[skill.Name] = skill;

        public Task SaveAsync(Skill skill)
        {
            _skills[skill.Name] = skill;
            return Task.CompletedTask;
        }

        public Task<Skill?> GetAsync(string name) => Task.FromResult(_skills.GetValueOrDefault(name));

        public Task<IReadOnlyList<Skill>> ListAsync() =>
            Task.FromResult<IReadOnlyList<Skill>>(_skills.Values.OrderBy(s => s.Name).ToList());

        public Task DeleteAsync(string name)
        {
            _skills.Remove(name);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Skill>> SearchAsync(
            string query, int maxResults, CancellationToken cancellationToken = default, float[]? queryEmbedding = null) =>
            Task.FromResult<IReadOnlyList<Skill>>([]);

        public Task<bool> UpdateResourceMetadataAsync(string skillName, SkillResource updated)
        {
            if (!_skills.TryGetValue(skillName, out var skill) || skill.Manifest is null)
                return Task.FromResult(false);

            var manifest = skill.Manifest.ToList();
            var index = manifest.FindIndex(r =>
                string.Equals(r.Filename, updated.Filename, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return Task.FromResult(false);

            manifest[index] = updated;
            _skills[skillName] = skill with { Manifest = manifest };
            return Task.FromResult(true);
        }
    }

    private sealed class StubWispExecutionLog(IReadOnlyList<WispExecutionRecord> records) : IWispExecutionLog
    {
        public Task AppendAsync(WispExecutionRecord record, CancellationToken ct = default) => Task.CompletedTask;

        public Task<IReadOnlyList<WispExecutionRecord>> QueryRecentAsync(
            DateTimeOffset since, int maxResults, CancellationToken ct = default) =>
            Task.FromResult(records);

        public Task<WispExecutionRecord?> FindRecentFailureAsync(
            string definitionHash, string? sessionId, CancellationToken ct = default) =>
            Task.FromResult<WispExecutionRecord?>(null);
    }

    private sealed class RecordingPublisher : IMessagePublisher
    {
        public List<(string Topic, ReflexApprovalRequestedEvent Event)> Published { get; } = [];

        public Task PublishAsync(string topic, MessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            var evt = envelope.GetPayload<ReflexApprovalRequestedEvent>()
                ?? throw new InvalidOperationException("expected a ReflexApprovalRequestedEvent payload");
            Published.Add((topic, evt));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class UnusedLlmClient : ILlmClient
    {
        public bool IsIdle => true;

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No LLM call expected in these tests");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ModelTier tier, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("No LLM call expected in these tests");
    }

    private sealed class StubActivityMonitor : IUserActivityMonitor
    {
        public void RecordActivity() { }
        public bool IsUserActive(TimeSpan idleThreshold) => false;
    }

    private sealed class EmptyLongTermMemory : ILongTermMemory
    {
        public Task SaveAsync(MemoryEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<MemoryEntry>> SearchAsync(MemorySearchCriteria criteria, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MemoryEntry>>([]);
        public Task<MemoryEntry?> GetAsync(string id, CancellationToken cancellationToken = default) =>
            Task.FromResult<MemoryEntry?>(null);
        public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListTagsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> ListCategoriesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    /// <summary>Always grants the slot immediately — mirrors DreamServiceTriggerTests' own double.</summary>
    private sealed class AlwaysFreeWorkSerializer : IAgentWorkSerializer
    {
        public Task<IAsyncDisposable> AcquireForUserAsync(CancellationToken ct) =>
            Task.FromResult<IAsyncDisposable>(new NullSlot());
        public Task<IScheduledTaskSlot?> TryAcquireForScheduledAsync(CancellationToken ct) =>
            Task.FromResult<IScheduledTaskSlot?>(new Slot(ct));

        private sealed class NullSlot : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        private sealed class Slot(CancellationToken token) : IScheduledTaskSlot
        {
            public CancellationToken Token { get; } = token;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
