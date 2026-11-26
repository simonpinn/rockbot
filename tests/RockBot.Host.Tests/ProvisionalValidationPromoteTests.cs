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
/// (wisp-risk-tiered-promotion): the gate reclassifies each wisp from its current body (never
/// trusting a stored, possibly null or stale, <see cref="SkillResource.RiskTier"/>). A ReadOnly
/// body still flips straight to live, but a Mutating one is withheld behind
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

    // A single confirmed read-only MCP step — classifies ReadOnly against StubDirectory.
    private const string ReadOnlyBody =
        """{"description":"scan","steps":[{"id":"a","gateway":"mcp","server":"calendar-mcp","tool":"get_events"}]}""";

    // A read, an LLM step, and a destructive MCP call — classifies Mutating.
    private const string MutatingBody =
        """{"description":"scan","steps":[{"id":"a","gateway":"mcp","server":"calendar-mcp","tool":"get_events"},{"id":"b","mode":"llm","prompt":"pick"},{"id":"c","gateway":"mcp","server":"calendar-mcp","tool":"delete_event"}]}""";

    private static SkillResource ProvisionalResource(WispRiskTier? tier, bool awaitingApproval = false) =>
        new(Filename, SkillResourceType.Wisp, "Per-account fan-out",
            Provisional: true,
            CreatedAt: Now.AddDays(-1),
            DefinitionHash: Hash,
            RiskTier: tier,
            AwaitingApproval: awaitingApproval);

    private static List<WispExecutionRecord> ThreeDistinctSessionSuccesses(string hash = Hash) =>
    [
        SuccessRecord("s1", Now.AddHours(-3), hash),
        SuccessRecord("s2", Now.AddHours(-2), hash),
        SuccessRecord("s3", Now.AddHours(-1), hash),
    ];

    private static WispExecutionRecord SuccessRecord(string sessionId, DateTimeOffset at, string hash = Hash) => new()
    {
        WispId = Guid.NewGuid().ToString("N")[..8],
        Description = "x",
        DefinitionHash = hash,
        Succeeded = true,
        StepCount = 1,
        StepsCompleted = 1,
        DurationMs = 5,
        Timestamp = at,
        SessionId = sessionId,
    };

    private static StubDirectory NewDirectory(string deleteFingerprint = "fp-delete") => new(
        new McpToolEntry("calendar-mcp", "get_events", Wrapper: null, Fingerprint: "fp-get",
            ReadOnlyHint: true, DestructiveHint: false),
        new McpToolEntry("calendar-mcp", "delete_event", Wrapper: null, Fingerprint: deleteFingerprint,
            ReadOnlyHint: false, DestructiveHint: true));

    private static FakeSkillStoreForPromoteTests SeedStore(SkillResource resource, string body)
    {
        var skillStore = new FakeSkillStoreForPromoteTests();
        skillStore.Seed(new Skill(SkillName, "Scan", "# Scan", Now.AddDays(-5), Manifest: [resource]));
        skillStore.Bodies[resource.Filename] = body;
        return skillStore;
    }

    private static DreamService CreateService(
        ISkillStore skillStore,
        IWispExecutionLog wispLog,
        IMessagePublisher? publisher = null,
        AgentIdentity? agentIdentity = null,
        IMcpToolDirectory? mcpToolDirectory = null) =>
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
            mcpToolDirectory: mcpToolDirectory,
            publisher: publisher,
            agentIdentity: agentIdentity);

    [TestMethod]
    public async Task Promote_ReadOnlyTier_FlipsProvisionalFalse_NoBroadcast()
    {
        var skillStore = SeedStore(ProvisionalResource(WispRiskTier.ReadOnly), ReadOnlyBody);
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent, NewDirectory());

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsFalse(entry.Provisional, "a ReadOnly-tier resource clearing the bar validates immediately");
        Assert.IsFalse(entry.AwaitingApproval);
        Assert.AreEqual(0, publisher.Published.Count, "no approval broadcast for a ReadOnly-tier resource");
    }

    [TestMethod]
    public async Task Promote_MutatingTier_SetsAwaitingApprovalTrue_PublishesOnce()
    {
        var skillStore = SeedStore(ProvisionalResource(WispRiskTier.Mutating), MutatingBody);
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent, NewDirectory());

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
    public async Task Promote_MutatingTier_ApprovalRequestCarriesOneSummaryPerStep()
    {
        // The human approving the candidate must be able to see what each step actually calls
        // (final-review I4) — built from the body on disk, one short string per step.
        var skillStore = SeedStore(ProvisionalResource(WispRiskTier.Mutating), MutatingBody);
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent, NewDirectory());

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var (_, evt) = publisher.Published.Single();
        Assert.IsNotNull(evt.StepSummaries);
        CollectionAssert.AreEqual(
            new[] { "mcp:calendar-mcp/get_events", "llm", "mcp:calendar-mcp/delete_event" },
            evt.StepSummaries.ToArray());
    }

    [TestMethod]
    public async Task Promote_MutatingTier_RestampsFingerprintsBeforeAwaitingApproval()
    {
        // A pending candidate must carry the fingerprints of the tools it was just validated
        // against (and lose any [tool changed: …] tag), or the next drift pass keeps bouncing it
        // back to provisional every cycle (final-review I2) — mirrors the ReadOnly branch.
        var stale = ProvisionalResource(WispRiskTier.Mutating) with
        {
            Description = "[tool changed: calendar-mcp/delete_event] Per-account fan-out",
            ToolFingerprints = new Dictionary<string, string>
            {
                ["calendar-mcp/get_events"] = "fp-get",
                ["calendar-mcp/delete_event"] = "fp-old",
            },
        };
        var skillStore = SeedStore(stale, MutatingBody);

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), new RecordingPublisher(), Agent,
            NewDirectory(deleteFingerprint: "fp-new"));

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsTrue(entry.AwaitingApproval);
        Assert.AreEqual("fp-new", entry.ToolFingerprints!["calendar-mcp/delete_event"]);
        Assert.AreEqual("Per-account fan-out", entry.Description);
    }

    [TestMethod]
    public async Task Promote_MutatingTierAlreadyAwaitingApproval_DoesNotRePublish()
    {
        // Simulates two 12-hour dream cycles against the same still-unapproved candidate: the
        // first cycle performs the false -> true transition and publishes once; the second cycle
        // (the human still hasn't acted) must be a complete no-op for this resource — this is the
        // transition guard, the single most important behavior in this task.
        var skillStore = SeedStore(ProvisionalResource(WispRiskTier.Mutating), MutatingBody);
        var publisher = new RecordingPublisher();
        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent, NewDirectory());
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
    public async Task Promote_NullRiskTier_ReadOnlyBody_ValidatesLive()
    {
        // A legacy (null-tier) resource is reclassified from its body: a genuinely read-only body
        // still validates the ordinary way, with no approval gate.
        var skillStore = SeedStore(ProvisionalResource(tier: null), ReadOnlyBody);
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent, NewDirectory());

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsFalse(entry.Provisional);
        Assert.IsFalse(entry.AwaitingApproval);
        Assert.AreEqual(WispRiskTier.ReadOnly, entry.RiskTier, "the fresh classification is stamped on promotion");
        Assert.AreEqual(0, publisher.Published.Count);
    }

    [TestMethod]
    public async Task Promote_NullRiskTier_MutatingBody_HeldForApproval()
    {
        // The gate must never trust a missing stamp (final-review C1): a null-tier resource whose
        // body is actually mutating is held for a human, not promoted live.
        var skillStore = SeedStore(ProvisionalResource(tier: null), MutatingBody);
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent, NewDirectory());

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsTrue(entry.Provisional);
        Assert.IsTrue(entry.AwaitingApproval);
        Assert.AreEqual(WispRiskTier.Mutating, entry.RiskTier);
        Assert.AreEqual(1, publisher.Published.Count);
    }

    [TestMethod]
    public async Task Promote_StaleReadOnlyStamp_MutatingBody_HeldForApproval()
    {
        // Nor a stale stamp: the body on disk is what goes live, so it is what gets classified.
        var skillStore = SeedStore(ProvisionalResource(WispRiskTier.ReadOnly), MutatingBody);
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent, NewDirectory());

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsTrue(entry.Provisional);
        Assert.IsTrue(entry.AwaitingApproval);
        Assert.AreEqual(1, publisher.Published.Count);
    }

    [TestMethod]
    public async Task RepairAttach_OfMutatingBody_OverPendingCandidate_IsHeldForApprovalAgain()
    {
        // End-to-end for final-review C1: a Mutating candidate already AwaitingApproval gets its
        // body rewritten by the repair loop's attach op. The rewritten body must not validate
        // purely statistically — after clearing the bar it is held (and re-broadcast) for a human.
        var skillStore = new InMemorySkillResourceStore();
        await skillStore.SaveAsync(new Skill(SkillName, "Scan", "# Scan", Now.AddDays(-5)));
        await skillStore.AttachResourceAsync(
            SkillName,
            new SkillResourceInput(Filename, SkillResourceType.Wisp, "Per-account fan-out", MutatingBody, Provisional: true),
            ProvisionalResource(WispRiskTier.Mutating, awaitingApproval: true));

        var directory = NewDirectory();
        var applier = new SkillResourceApplier(skillStore, NullLogger<SkillResourceApplier>.Instance, directory);
        var change = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            skill = SkillName,
            filename = Filename,
            op = "attach",
            type = "Wisp",
            description = "Per-account fan-out (repaired)",
            content = MutatingBody.Replace("\"pick\"", "\"pick the right one\""),
        });
        await applier.ApplyAsync(new RepairTicket(
            Id: "t-1",
            PatternKey: "p|q|r",
            Target: RepairTarget.SkillResource,
            Change: change,
            Verify: new VerifyShape("svr", "tool", System.Text.Json.JsonDocument.Parse("{}").RootElement,
                new VerifyExpectation(VerifyExpectationKind.Success)),
            Attempts: [],
            Status: RepairStatus.Open,
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: DateTimeOffset.UtcNow), CancellationToken.None);

        var attached = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.AreEqual(WispRiskTier.Mutating, attached.RiskTier, "the repair attach stamps the rewritten body's tier");
        Assert.IsFalse(attached.AwaitingApproval, "a rewritten body is a new candidate, not the one already pending");

        var publisher = new RecordingPublisher();
        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses(attached.DefinitionHash!)),
            publisher, Agent, directory);

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsTrue(entry.Provisional, "a repaired Mutating body must never go live on the statistical bar alone");
        Assert.IsTrue(entry.AwaitingApproval);
        Assert.AreEqual(1, publisher.Published.Count, "the new body gets its own approval request");
    }

    [TestMethod]
    public async Task Promote_StaleAwaitingApproval_ReclassifiedReadOnly_ClearsAwaitingApproval()
    {
        // A candidate parked AwaitingApproval=true under a Mutating classification (e.g. the MCP
        // directory wasn't indexed yet) can later reclassify ReadOnly from the same body once the
        // directory resolves. That cycle takes the ReadOnly promote branch, not the Mutating one —
        // it must still clear AwaitingApproval, or the resource goes live with a stale pending card
        // still showing (final-review re-review M1): a stray Reject on that card would then delete
        // a now-live reflex.
        var skillStore = SeedStore(ProvisionalResource(WispRiskTier.Mutating, awaitingApproval: true), ReadOnlyBody);
        var publisher = new RecordingPublisher();

        var service = CreateService(
            skillStore, new StubWispExecutionLog(ThreeDistinctSessionSuccesses()), publisher, Agent, NewDirectory());

        await ((IDreamCycleTrigger)service).TriggerWispAnalysisAsync();

        var entry = (await skillStore.GetAsync(SkillName))!.Manifest!.Single();
        Assert.IsFalse(entry.Provisional, "reclassified ReadOnly this cycle — validates on the lower bar");
        Assert.IsFalse(entry.AwaitingApproval, "must not leave a live reflex still flagged as pending human approval");
        Assert.AreEqual(WispRiskTier.ReadOnly, entry.RiskTier);
    }

    // ── Fakes (local equivalents — RockBot.Host.Tests fakes are internal and can't be shared
    // across test files any more than across projects; mirrors DreamServiceTriggerTests' and
    // DreamServiceWispSuccessTests' own local copies) ──────────────────────────────────────

    private sealed class FakeSkillStoreForPromoteTests : ISkillStore
    {
        private readonly Dictionary<string, Skill> _skills = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Resource bodies by filename (the tests use a single skill).</summary>
        public Dictionary<string, string> Bodies { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Seed(Skill skill) => _skills[skill.Name] = skill;

        public Task<string?> GetResourceAsync(string skillName, string filename) =>
            Task.FromResult(Bodies.TryGetValue(filename, out var body) ? body : null);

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

    private sealed class StubDirectory(params McpToolEntry[] entries) : IMcpToolDirectory
    {
        public IToolExecutor WrapperExecutor => throw new NotSupportedException();

        public McpToolEntry? Resolve(string? serverName, string tool) =>
            entries.FirstOrDefault(e => e.ServerName == serverName && e.ToolName == tool);

        public IReadOnlyList<McpToolEntry> ForServer(string serverName) =>
            entries.Where(e => e.ServerName == serverName).ToList();

        public bool IsServerIndexed(string serverName) => entries.Any(e => e.ServerName == serverName);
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
