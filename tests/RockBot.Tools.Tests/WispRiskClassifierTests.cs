namespace RockBot.Tools.Tests;

/// <summary>
/// <see cref="WispRiskClassifier"/> (wisp-risk-tiered-promotion): a wisp is
/// <see cref="WispRiskTier.ReadOnly"/> only when every step is a direct call to an MCP tool that
/// the directory currently resolves with a confirmed read-only, non-destructive hint. Any doubt —
/// an LLM-mode step, a non-MCP gateway, an unresolvable tool, a missing/false read-only hint, a
/// true destructive hint, no steps at all, or unparsable JSON — is <see cref="WispRiskTier.Mutating"/>.
/// </summary>
[TestClass]
public class WispRiskClassifierTests
{
    [TestMethod]
    public void SummarizeSteps_OneShortStringPerStep()
    {
        var json = """
            {"steps":[
              {"id":"a","gateway":"mcp","server":"calendar-mcp","tool":"get_events"},
              {"id":"b","mode":"llm","prompt":"pick"},
              {"id":"c","gateway":"mcp","tool":"calendar-mcp__delete_event"},
              {"id":"d","gateway":"mcp"},
              42
            ]}
            """;

        CollectionAssert.AreEqual(
            new[] { "mcp:calendar-mcp/get_events", "llm", "mcp:calendar-mcp__delete_event", "unknown", "unknown" },
            WispRiskClassifier.SummarizeSteps(json).ToArray());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("not json")]
    [DataRow("""{"description":"no steps"}""")]
    public void SummarizeSteps_NoParseableSteps_ReturnsEmpty(string? json) =>
        Assert.AreEqual(0, WispRiskClassifier.SummarizeSteps(json).Count);

    [TestMethod]
    public void Classify_AllStepsReadOnlyMcp_ReturnsReadOnly()
    {
        var directory = DirectoryWith(("trello", "list_cards", readOnly: true, destructive: false));
        var json = """{"steps":[{"id":"s1","mode":"direct","gateway":"mcp","server":"trello","tool":"list_cards"}]}""";

        Assert.AreEqual(WispRiskTier.ReadOnly, WispRiskClassifier.Classify(json, directory));
    }

    [TestMethod]
    public void Classify_AnyDestructiveStep_ReturnsMutating()
    {
        var directory = DirectoryWith(
            ("trello", "list_cards", readOnly: true, destructive: false),
            ("trello", "update_card", readOnly: false, destructive: false));
        var json = """{"steps":[{"id":"s1","mode":"direct","gateway":"mcp","server":"trello","tool":"list_cards"},{"id":"s2","mode":"direct","gateway":"mcp","server":"trello","tool":"update_card"}]}""";

        Assert.AreEqual(WispRiskTier.Mutating, WispRiskClassifier.Classify(json, directory));
    }

    [TestMethod]
    public void Classify_LlmModeStep_ReturnsMutating()
    {
        var json = """{"steps":[{"id":"s1","mode":"llm","prompt":"do the thing"}]}""";
        Assert.AreEqual(WispRiskTier.Mutating, WispRiskClassifier.Classify(json, directory: null));
    }

    [TestMethod]
    public void Classify_NonMcpGatewayStep_ReturnsMutating()
    {
        var json = """{"steps":[{"id":"s1","mode":"direct","gateway":"web","tool":"web_search"}]}""";
        Assert.AreEqual(WispRiskTier.Mutating, WispRiskClassifier.Classify(json, directory: null));
    }

    [TestMethod]
    public void Classify_UnresolvableTool_ReturnsMutating()
    {
        var directory = DirectoryWith(); // empty — nothing resolves
        var json = """{"steps":[{"id":"s1","mode":"direct","gateway":"mcp","server":"trello","tool":"list_cards"}]}""";

        Assert.AreEqual(WispRiskTier.Mutating, WispRiskClassifier.Classify(json, directory));
    }

    [TestMethod]
    public void Classify_EmptyStepsOrUnparsableJson_ReturnsMutatingWithoutThrowing()
    {
        Assert.AreEqual(WispRiskTier.Mutating, WispRiskClassifier.Classify("""{"steps":[]}""", directory: null));
        Assert.AreEqual(WispRiskTier.Mutating, WispRiskClassifier.Classify("not json", directory: null));
        Assert.AreEqual(WispRiskTier.Mutating, WispRiskClassifier.Classify(null, directory: null));
    }

    [TestMethod]
    public void Classify_ReadOnlyHintTrueButDestructiveHintAlsoTrue_ReturnsMutating()
    {
        // The brief's forcing-condition list calls out "DestructiveHint == true" as its own
        // trigger, distinct from "ReadOnlyHint != true" — exercise it directly even though the
        // two happen to coincide in every other fixture here.
        var directory = DirectoryWith(("trello", "archive_board", readOnly: true, destructive: true));
        var json = """{"steps":[{"id":"s1","mode":"direct","gateway":"mcp","server":"trello","tool":"archive_board"}]}""";

        Assert.AreEqual(WispRiskTier.Mutating, WispRiskClassifier.Classify(json, directory));
    }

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
}
