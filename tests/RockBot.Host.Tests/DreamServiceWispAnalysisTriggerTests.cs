using RockBot.Tools;

namespace RockBot.Host.Tests;

/// <summary>
/// Candidate-group selection for the wisp-success-analysis pass, extracted so the
/// explicit-target bypass (used by the on-demand "fast iteration" trigger) is
/// testable without standing up the full DreamService + LLM stack. Mirrors
/// DreamServiceWispSuccessTests' "outer shape is unit-tested, LLM-driven half is
/// covered by the directive prompt" approach.
/// </summary>
[TestClass]
public class DreamServiceWispAnalysisTriggerTests
{
    // Single-step wisp bodies used to drive WispRiskClassifier toward each tier
    // (wisp-risk-tiered-promotion). Mirrors WispRiskClassifierTests' fixtures.
    private const string ReadOnlyBody =
        """{"description":"x","steps":[{"id":"s1","mode":"Direct","gateway":"Mcp","server":"graph-mail","tool":"list_messages","params":{}}]}""";
    private const string MutatingBody =
        """{"description":"x","steps":[{"id":"s1","mode":"Direct","gateway":"Mcp","server":"graph-mail","tool":"delete_message","params":{}}]}""";

    private static WispExecutionRecord Record(
        string wispId, string shapeHash, bool succeeded, DateTimeOffset timestamp, string description = "x",
        string? definitionBody = null) =>
        new()
        {
            WispId = wispId,
            Description = description,
            DefinitionHash = "def-" + shapeHash,
            ShapeHash = shapeHash,
            Succeeded = succeeded,
            StepCount = 1,
            StepsCompleted = succeeded ? 1 : 0,
            DurationMs = 10,
            Timestamp = timestamp,
            DefinitionBody = definitionBody,
        };

    // Mirrors SpawnWispsExecutorTests' DirectoryWith/StubDirectory (RockBot.Wisp.Tests) and
    // WispRiskClassifierTests' own equivalent (RockBot.Tools.Tests) — can't be shared across
    // projects since all three are internal, so a local equivalent lives here too.
    private static IMcpToolDirectory DirectoryWith(
        params (string server, string tool, bool readOnly, bool destructive)[] tools)
    {
        var entries = new Dictionary<(string?, string), McpToolEntry>();
        foreach (var (server, tool, readOnly, destructive) in tools)
            entries[(server, tool)] = new McpToolEntry(server, tool, null, null, readOnly, destructive);
        return new StubDirectory(entries);
    }

    private sealed class StubDirectory(Dictionary<(string?, string), McpToolEntry> entries) : IMcpToolDirectory
    {
        public IToolExecutor WrapperExecutor => throw new NotSupportedException();
        public McpToolEntry? Resolve(string? serverName, string tool) => entries.GetValueOrDefault((serverName, tool));
        public IReadOnlyList<McpToolEntry> ForServer(string serverName) => [];
        public bool IsServerIndexed(string serverName) => false;
    }

    [TestMethod]
    public void SelectCandidateGroups_NoRequest_OnlyKeepsGroupsMeetingThreshold()
    {
        var now = DateTimeOffset.UtcNow;
        var recent = new List<WispExecutionRecord>
        {
            Record("w1", "hot-hash", true, now),
            Record("w2", "hot-hash", true, now),
            Record("w3", "hot-hash", true, now),
            Record("w4", "cold-hash", true, now),
        };

        var groups = DreamService.SelectWispSuccessCandidateGroups(
            recentRecords: recent, allRecords: recent, readOnlyThreshold: 3, mutatingThreshold: 3,
            directory: null, request: null);

        Assert.AreEqual(1, groups.Count);
        Assert.AreEqual("hot-hash", groups[0].Key);
    }

    [TestMethod]
    public void SelectCandidateGroups_NoRequest_ExcludesGroupWithAnyFailure()
    {
        var now = DateTimeOffset.UtcNow;
        var recent = new List<WispExecutionRecord>
        {
            Record("w1", "flaky-hash", true, now),
            Record("w2", "flaky-hash", true, now),
            Record("w3", "flaky-hash", false, now),
        };

        var groups = DreamService.SelectWispSuccessCandidateGroups(
            recentRecords: recent, allRecords: recent, readOnlyThreshold: 3, mutatingThreshold: 3,
            directory: null, request: null);

        Assert.AreEqual(0, groups.Count);
    }

    [TestMethod]
    public void SelectCandidateGroups_ExplicitShapeHashTarget_BypassesThresholdAndWindow()
    {
        var now = DateTimeOffset.UtcNow;
        // Only 1 occurrence, and it's outside "recent" (simulating aged out of the
        // 7-day lookback) but present in the full history.
        var old = new List<WispExecutionRecord> { Record("w1", "rare-hash", true, now.AddDays(-30)) };
        var recent = new List<WispExecutionRecord>();

        var request = new WispAnalysisTriggerRequest(TargetShapeHashes: ["rare-hash"]);

        var groups = DreamService.SelectWispSuccessCandidateGroups(
            recentRecords: recent, allRecords: old, readOnlyThreshold: 3, mutatingThreshold: 3,
            directory: null, request: request);

        Assert.AreEqual(1, groups.Count);
        Assert.AreEqual("rare-hash", groups[0].Key);
    }

    [TestMethod]
    public void SelectCandidateGroups_ExplicitDescriptionTarget_BypassesThresholdAndWindow()
    {
        var now = DateTimeOffset.UtcNow;
        var old = new List<WispExecutionRecord>
        {
            Record("w1", "board-scan-hash", true, now.AddDays(-30), description: "ALX board per-list dump"),
        };

        var request = new WispAnalysisTriggerRequest(DescriptionContains: "ALX board");

        var groups = DreamService.SelectWispSuccessCandidateGroups(
            recentRecords: [], allRecords: old, readOnlyThreshold: 3, mutatingThreshold: 3,
            directory: null, request: request);

        Assert.AreEqual(1, groups.Count);
        Assert.AreEqual("board-scan-hash", groups[0].Key);
    }

    [TestMethod]
    public void SelectCandidateGroups_ExplicitTarget_StillExcludesAnyFailure()
    {
        var now = DateTimeOffset.UtcNow;
        var old = new List<WispExecutionRecord>
        {
            Record("w1", "rare-hash", true, now.AddDays(-30)),
            Record("w2", "rare-hash", false, now.AddDays(-29)),
        };

        var request = new WispAnalysisTriggerRequest(TargetShapeHashes: ["rare-hash"]);

        var groups = DreamService.SelectWispSuccessCandidateGroups(
            recentRecords: [], allRecords: old, readOnlyThreshold: 3, mutatingThreshold: 3,
            directory: null, request: request);

        Assert.AreEqual(0, groups.Count, "a targeted candidate with any failed run must never be force-included");
    }

    [TestMethod]
    public void SelectCandidateGroups_TargetAlsoNormallyQualifying_AppearsOnce()
    {
        var now = DateTimeOffset.UtcNow;
        var recent = new List<WispExecutionRecord>
        {
            Record("w1", "hot-hash", true, now),
            Record("w2", "hot-hash", true, now),
            Record("w3", "hot-hash", true, now),
        };

        var request = new WispAnalysisTriggerRequest(TargetShapeHashes: ["hot-hash"]);

        var groups = DreamService.SelectWispSuccessCandidateGroups(
            recentRecords: recent, allRecords: recent, readOnlyThreshold: 3, mutatingThreshold: 3,
            directory: null, request: request);

        Assert.AreEqual(1, groups.Count);
        Assert.AreEqual(3, groups[0].Count());
    }

    [TestMethod]
    public void SelectCandidateGroups_RequestWithNoMatchingTarget_OnlyNormalGroupsReturned()
    {
        var now = DateTimeOffset.UtcNow;
        var recent = new List<WispExecutionRecord>
        {
            Record("w1", "hot-hash", true, now),
            Record("w2", "hot-hash", true, now),
            Record("w3", "hot-hash", true, now),
        };

        var request = new WispAnalysisTriggerRequest(TargetShapeHashes: ["no-such-hash"]);

        var groups = DreamService.SelectWispSuccessCandidateGroups(
            recentRecords: recent, allRecords: recent, readOnlyThreshold: 3, mutatingThreshold: 3,
            directory: null, request: request);

        Assert.AreEqual(1, groups.Count);
        Assert.AreEqual("hot-hash", groups[0].Key);
    }

    // ── Risk-tiered thresholds (wisp-risk-tiered-promotion) ─────────────────────

    [TestMethod]
    public void SelectGroups_ReadOnlyShapeBelowMutatingThreshold_StillSelectedAtReadOnlyThreshold()
    {
        var now = DateTimeOffset.UtcNow;
        var readOnlyRecord = Record("w1", "ro-hash", true, now, definitionBody: ReadOnlyBody);
        var directory = DirectoryWith(("graph-mail", "list_messages", readOnly: true, destructive: false));

        var groups = DreamService.SelectWispSuccessCandidateGroups(
            recentRecords: [readOnlyRecord], allRecords: [readOnlyRecord],
            readOnlyThreshold: 1, mutatingThreshold: 3, directory: directory, request: null);

        Assert.AreEqual(1, groups.Count);
    }

    [TestMethod]
    public void SelectGroups_MutatingShapeBelowMutatingThreshold_NotSelected()
    {
        var now = DateTimeOffset.UtcNow;
        var mutRecord1 = Record("w1", "mut-hash", true, now, definitionBody: MutatingBody);
        var mutRecord2 = Record("w2", "mut-hash", true, now, definitionBody: MutatingBody);
        // delete_message resolves with destructive=true, so WispRiskClassifier forces Mutating.
        var directory = DirectoryWith(("graph-mail", "delete_message", readOnly: false, destructive: true));

        var groups = DreamService.SelectWispSuccessCandidateGroups(
            recentRecords: [mutRecord1, mutRecord2], allRecords: [mutRecord1, mutRecord2],
            readOnlyThreshold: 1, mutatingThreshold: 3, directory: directory, request: null);

        Assert.AreEqual(0, groups.Count, "the lower ReadOnly threshold must not leak into the Mutating lane");
    }
}
