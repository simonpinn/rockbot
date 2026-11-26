# Wisp Risk Tiering Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Any successful wisp — regardless of which session ran it — becomes a reflex candidate.
A read-only wisp (every step a confirmed-safe MCP tool) earns that almost instantly. A mutating
wisp still earns the existing statistical bar, then waits in the Reflex Activity panel for an
explicit human approval before it's ever registered as a callable, zero-deliberation tool.

**Architecture:** Thread the MCP SDK's existing (but currently dropped) read-only/destructive tool
annotations through `IMcpToolDirectory`, classify each wisp from its step list against them, and
branch both existing promotion paths (eager scheduled-task capture, Dream's statistical mining
pass) on the result. A `Mutating`-tier candidate that clears validation sets a new
`AwaitingApproval` flag instead of going live; a new bus topic pair (agent → UI broadcast, UI →
agent decision) and a small Blazor panel close the loop.

**Tech Stack:** .NET 10, `ModelContextProtocol.Core` 2.2.0 (MCP C# SDK), RabbitMQ via
`RockBot.Messaging`, Blazor Server (`RockBot.UserProxy.Blazor`), MSTest.

**Spec:** `design/wisp-risk-tiered-promotion.md` — read both before starting; this plan argues
from that document and does not repeat its rationale.

## Global Constraints

- Every new field on `SkillResource`/`McpServerSummary`/`McpToolEntry`/`DreamOptions` is optional
  with a safe default — additive schema, no `ISchemaMigration`, per CLAUDE.md's "Persisted store
  schemas" convention.
- `ReflexToolCatalog`'s `Type == Wisp && !Provisional` gate is never touched or duplicated — every
  change here only ever operates by setting `Provisional`/`AwaitingApproval` on a `SkillResource`.
- Match each touched area's **local** test convention, not CLAUDE.md's blanket "Rocks" statement:
  `DreamService`, `SpawnWispsExecutor`, and `ISkillStore`-shaped dependencies are tested in this
  codebase with hand-written fakes (`InMemorySkillStoreForSuccessTests`, `FakeToolRegistry`,
  `StubSkillStore`, etc.), not Rocks-generated mocks. Follow the sibling tests in whichever file
  you're extending.
- `DecideProvisionalAction` (pure, static, `DreamService.cs:5941`) needs **no signature change** —
  tier branching happens only in its caller's `switch`, confirmed during design review.
- `SelectWispSuccessCandidateGroups` (`internal static`, `DreamService.cs:5446`) is directly unit
  tested at ≥3 call sites in `tests/RockBot.Host.Tests/DreamServiceWispAnalysisTriggerTests.cs`
  using its current single-`threshold` signature — every one of those call sites must be updated
  in the same task that changes the signature, or the build breaks.
- Nullable reference types and async-first apply throughout, per CLAUDE.md.

## Review Focus

- A wisp with zero steps, or a `DefinitionBody` that isn't valid JSON — `WispRiskClassifier` must
  return `Mutating` without throwing, not propagate a parse exception into a dream cycle or an
  eager-promotion path. (Task 2)
- `IMcpToolDirectory.Resolve`'s three distinct return branches (typed-wrapper hit, untyped
  fallback hit via server index, no-server-name typed-name lookup) must each carry the new hint
  fields through correctly — a classifier that only works for the common branch would silently
  under- or over-classify tools reached the other two ways. (Task 1)
- The Dream pass's statistical threshold is checked on a 12-hour cron with a *global* watermark —
  a `Mutating` candidate already sitting `AwaitingApproval=true` must not be re-decided/re-broadcast
  on every subsequent cycle while it waits. (Task 5)
- A second decision message for a candidate that's already been resolved (approved once already,
  or removed by an earlier Reject, or removed by the unrelated failure-threshold path while
  awaiting approval) must not throw in the agent-side handler — "resource not found" is an
  expected, not exceptional, outcome of a stale UI click. (Task 8)
- A pre-existing `SkillResource` with `RiskTier == null` (every resource that existed before this
  ships) must never be routed into the `AwaitingApproval` branch — only a resource explicitly
  tagged `Mutating` is held for approval; `null` and `ReadOnly` both validate exactly as they do
  today. (Task 5)

---

### Task 1: Thread MCP read-only/destructive hints through `IMcpToolDirectory`

**Files:**
- Modify: `src/RockBot.Tools.Mcp/McpServerSummary.cs`
- Modify: `src/RockBot.Agent/McpBridge/McpBridgeService.cs` (`ComputeFingerprints`, ~lines
  1048-1064, and its call site folding the result into a `McpServerSummary with { ... }`, ~lines
  660-693)
- Modify: `src/RockBot.Tools.Abstractions/IMcpToolDirectory.cs` (`McpToolEntry`)
- Modify: `src/RockBot.Tools.Mcp/McpToolDirectory.cs` (all four `McpToolEntry` construction sites;
  the existing private `FingerprintOf` helper gets a sibling)
- Test: the existing test file covering `McpToolDirectory` (find it under
  `tests/RockBot.Tools.Mcp.Tests/`; create `McpToolDirectoryTests.cs` there if none exists yet)

**Interfaces:**
- Produces: `McpToolEntry.ReadOnlyHint` (`bool?`), `McpToolEntry.DestructiveHint` (`bool?`) —
  Task 2 consumes these via `IMcpToolDirectory.Resolve(server, tool)?.ReadOnlyHint`/`DestructiveHint`.
- Produces: `McpServerSummary.ToolReadOnlyHints`/`ToolDestructiveHints` (`Dictionary<string, bool>`,
  default `[]`) — internal to this task and `McpToolDirectory`, not consumed elsewhere directly.

- [ ] **Step 1: Write the failing test**

```csharp
[TestMethod]
public void Resolve_ToolWithReadOnlyHint_CarriesItThrough()
{
    var directory = BuildDirectoryWithSummary(new McpServerSummary
    {
        ServerName = "trello",
        ToolNames = ["list_cards"],
        ToolFingerprints = new() { ["list_cards"] = "fp1" },
        ToolReadOnlyHints = new() { ["list_cards"] = true },
        ToolDestructiveHints = new() { ["list_cards"] = false },
    });

    var entry = directory.Resolve("trello", "list_cards");

    Assert.AreEqual(true, entry?.ReadOnlyHint);
    Assert.AreEqual(false, entry?.DestructiveHint);
}

[TestMethod]
public void Resolve_ToolWithNoDeclaredHints_ResolvesNullNotFalse()
{
    var directory = BuildDirectoryWithSummary(new McpServerSummary
    {
        ServerName = "trello",
        ToolNames = ["mystery_tool"],
    });

    var entry = directory.Resolve("trello", "mystery_tool");

    Assert.IsNull(entry?.ReadOnlyHint);
    Assert.IsNull(entry?.DestructiveHint);
}

[TestMethod]
public void Resolve_NoServerName_TypedNameLookupCarriesHintsThrough()
{
    // The no-serverName branch (McpToolDirectory.cs's catalog.TryGet(tool, ...) path) —
    // must resolve via the typed wrapper's own server/tool, not just the serverName-given path.
    var directory = BuildDirectoryWithTypedWrapper(
        serverName: "trello", toolName: "list_cards", typedName: "trello__list_cards",
        readOnly: true, destructive: false);

    var entry = directory.Resolve(serverName: null, "trello__list_cards");

    Assert.AreEqual(true, entry?.ReadOnlyHint);
}

[TestMethod]
public void Resolve_ServerNameGivenButNoWrapper_UntypedFallbackCarriesHintsThrough()
{
    // The untyped-fallback branch — a tool with no typed wrapper, resolved only via the
    // server summary's own ToolNames list, not through McpWrapperCatalog at all.
    var directory = BuildDirectoryWithSummaryOnly(new McpServerSummary
    {
        ServerName = "trello",
        ToolNames = ["unwrapped_tool"],
        ToolReadOnlyHints = new() { ["unwrapped_tool"] = true },
    }); // deliberately no matching wrapper registered in the catalog

    var entry = directory.Resolve("trello", "unwrapped_tool");

    Assert.AreEqual(true, entry?.ReadOnlyHint);
    Assert.IsNull(entry?.Wrapper);
}
```

Use whatever existing helper this test file already has for constructing an indexed
`McpToolDirectory` against a hand-built `McpServerSummary`/catalog (mirror the pattern the
existing `Resolve`/`ForServer` tests already use for the typed-wrapper and untyped-fallback cases
specifically — don't invent a new fixture style; these two branches should already have existing
fingerprint-only tests to model the new ones on).

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~McpToolDirectoryTests"`
Expected: compile error (`ToolReadOnlyHints`/`ReadOnlyHint` don't exist yet) or FAIL once it compiles.

- [ ] **Step 3: Add the two dictionaries to `McpServerSummary`**

```csharp
public Dictionary<string, bool> ToolReadOnlyHints { get; init; } = [];
public Dictionary<string, bool> ToolDestructiveHints { get; init; } = [];
```
Directly beside the existing `ToolFingerprints` field.

- [ ] **Step 4: Populate them in `McpBridgeService.ComputeFingerprints`**

Add a sibling loop over the same `tools` parameter (`IReadOnlyList<McpClientTool>`) already in
scope there, reading `tool.ProtocolTool?.Annotations?.ReadOnlyHint`/`DestructiveHint` and adding to
two new `Dictionary<string, bool>` only when the SDK returns a non-null value (`TryAdd` keyed by
`tool.Name`, matching the existing fingerprint loop's own key). Return them alongside the existing
tuple (widen `ComputeFingerprints`'s return shape — a plain tuple or a small local record, builder's
call) and fold both into the `McpServerSummary with { ... }` at the existing call site the same way
`ToolFingerprints` is threaded today. Leave the second, fallback `McpServerSummary` construction
(~line 1607-1618) untouched — it already omits `ToolFingerprints` too; not this task's problem.

- [ ] **Step 5: Add the two nullable fields to `McpToolEntry`**

```csharp
public sealed record McpToolEntry(
    string ServerName, string ToolName, ToolRegistration? Wrapper, string? Fingerprint,
    bool? ReadOnlyHint = null, bool? DestructiveHint = null);
```

- [ ] **Step 6: Populate them at all four `McpToolEntry` construction sites in `McpToolDirectory.cs`**

Add a `HintOf`-shaped private helper mirroring the existing `FingerprintOf(McpServerSummary?,
string)`, returning `(bool? ReadOnly, bool? Destructive)` by looking the tool name up in the
resolved summary's two new dictionaries (`TryGetValue`, default `null` on miss). Call it alongside
every existing `FingerprintOf(...)` call at all four construction sites (~lines 19-20, 30-31, 42,
50-51).

- [ ] **Step 7: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~McpToolDirectoryTests"`
Expected: PASS.

- [ ] **Step 8: Run the full `RockBot.Tools.Mcp` and `RockBot.Agent` test suites**

Run: `dotnet test --filter "FullyQualifiedName~RockBot.Tools.Mcp|FullyQualifiedName~McpBridgeService"`
Expected: PASS — confirms the `ComputeFingerprints` signature widening didn't break an existing
caller.

- [ ] **Step 9: Commit**

```bash
git add src/RockBot.Tools.Mcp/McpServerSummary.cs src/RockBot.Agent/McpBridge/McpBridgeService.cs \
  src/RockBot.Tools.Abstractions/IMcpToolDirectory.cs src/RockBot.Tools.Mcp/McpToolDirectory.cs \
  tests/RockBot.Tools.Mcp.Tests/McpToolDirectoryTests.cs
git commit -m "feat: thread MCP read-only/destructive hints through IMcpToolDirectory"
```

---

### Task 2: `WispRiskClassifier` and `SkillResource.RiskTier`

**Files:**
- Create: `src/RockBot.Tools.Abstractions/WispRiskClassifier.cs`
- Modify: `src/RockBot.Host.Abstractions/SkillResource.cs`
- Test: `tests/RockBot.Tools.Abstractions.Tests/WispRiskClassifierTests.cs` (create; mirror
  whichever test file covers `WispToolFingerprints` in the same project for fixture/style)

**Interfaces:**
- Consumes: `IMcpToolDirectory.Resolve(string?, string)` (Task 1).
- Produces: `WispRiskTier { ReadOnly, Mutating }` enum and
  `WispRiskClassifier.Classify(string? definitionJson, IMcpToolDirectory? directory) : WispRiskTier`
  — Tasks 3 and 4 both call this. Produces `SkillResource.RiskTier` (`WispRiskTier?`, default
  `null`) — Tasks 3, 4, and 5 all read/write it.

- [ ] **Step 1: Write the failing tests**

```csharp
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
    var json = """{"steps":[
        {"id":"s1","mode":"direct","gateway":"mcp","server":"trello","tool":"list_cards"},
        {"id":"s2","mode":"direct","gateway":"mcp","server":"trello","tool":"update_card"}]}""";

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
```

Write a small local `DirectoryWith(params (string server, string tool, bool readOnly, bool
destructive)[] tools)` test helper building a fake `IMcpToolDirectory` — this project has no DI
container in play, a hand-rolled fake implementing the three-method interface is simplest.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~WispRiskClassifierTests"`
Expected: FAIL (type doesn't exist).

- [ ] **Step 3: Implement `WispRiskTier` and `WispRiskClassifier.Classify`**

```csharp
public enum WispRiskTier { ReadOnly, Mutating }

public static class WispRiskClassifier
{
    public static WispRiskTier Classify(string? definitionJson, IMcpToolDirectory? directory)
    {
        // Parse steps directly (do not reuse WispToolFingerprints.References — it silently
        // skips non-mcp-gateway and would hide exactly the steps that must force Mutating).
        // Walk every step; any of these forces Mutating immediately:
        //   - mode == "llm"
        //   - gateway != "mcp"
        //   - directory is null, or Resolve(server, tool) is null,
        //     or ReadOnlyHint != true, or DestructiveHint == true
        // A wisp with zero qualifying steps, or JSON that doesn't parse, is Mutating.
        // Only ReadOnly if every single step clears the bar above.
    }
}
```

Parse with `System.Text.Json.JsonDocument`, wrapped in try/catch returning `Mutating` on any
`JsonException` — mirror `WispToolFingerprints.References`'s own defensive parsing style in the
same project.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~WispRiskClassifierTests"`
Expected: PASS.

- [ ] **Step 5: Add `RiskTier` to `SkillResource`**

```csharp
/// <summary>
/// For Wisp resources: whether every step resolves to a confirmed read-only, non-destructive
/// MCP tool (<see cref="WispRiskClassifier"/>), computed once at capture time. Null for
/// non-wisp resources and for wisp resources captured before this field existed — every
/// downstream check treats null the same as Mutating, the safe default.
/// </summary>
public WispRiskTier? RiskTier { get; init; } = null;
```

- [ ] **Step 6: Run the full `RockBot.Host.Abstractions` test suite**

Run: `dotnet test --filter "FullyQualifiedName~RockBot.Host.Abstractions"`
Expected: PASS — confirms the additive record field doesn't break existing `SkillResource`
construction/equality tests.

- [ ] **Step 7: Commit**

```bash
git add src/RockBot.Tools.Abstractions/WispRiskClassifier.cs src/RockBot.Host.Abstractions/SkillResource.cs \
  tests/RockBot.Tools.Abstractions.Tests/WispRiskClassifierTests.cs
git commit -m "feat: add WispRiskClassifier and SkillResource.RiskTier"
```

---

### Task 3: Eager scheduled-task capture stamps `RiskTier`

**Files:**
- Modify: `src/RockBot.Wisp/SpawnWispsExecutor.cs` (`TryEagerPromoteAsync`)
- Test: `tests/RockBot.Wisp.Tests/SpawnWispsExecutorTests.cs`

**Interfaces:**
- Consumes: `WispRiskClassifier.Classify` (Task 2), `SkillResource.RiskTier` (Task 2).
- Produces: nothing new downstream — this task only makes an existing capture path stamp a field
  Task 5 later reads.

**Note on existing coverage:** the current `CreateSpawnExecutor` test helper
(`SpawnWispsExecutorTests.cs:699-710`) passes `executionLog: null` and omits `skillStore`, so
`TryEagerPromoteAsync` early-returns in every existing test — there is **no existing test coverage
of eager promotion at all**. This task adds a new helper variant rather than retrofitting the
existing one, and scopes its tests to the tier-stamping behavior only; it is not responsible for
backfilling general eager-promotion coverage that was never there.

- [ ] **Step 1: Write the failing test**

```csharp
[TestMethod]
public async Task TryEagerPromote_ReadOnlyShape_AttachesWithReadOnlyRiskTier()
{
    var skillStore = new InMemorySkillStoreForSuccessTests(); // reuse the Host.Tests fake if
                                                                 // accessible from this project,
                                                                 // else a local equivalent fake
    await skillStore.SaveAsync(new Skill("patrol/calendar-scan", "Scan", "# Scan", DateTimeOffset.UtcNow));
    var directory = DirectoryWith(("graph-mail", "list_messages", readOnly: true, destructive: false));
    var executor = CreateSpawnExecutorWithPromotion(skillStore, directory, out var executionLog);

    // Run the same read-only shape twice (threshold default 2) from a "patrol/..." session,
    // via the executor's normal ExecuteAsync path, then assert the attached resource:
    var skill = await skillStore.GetAsync("patrol/calendar-scan");
    var entry = skill!.Manifest!.Single();
    Assert.AreEqual(WispRiskTier.ReadOnly, entry.RiskTier);
}

[TestMethod]
public async Task TryEagerPromote_MutatingShape_AttachesWithMutatingRiskTier()
{
    // Same shape, but using a tool with destructive: true (or no directory at all) —
    // asserts entry.RiskTier == WispRiskTier.Mutating.
}
```

Add a `CreateSpawnExecutorWithPromotion(ISkillStore, IMcpToolDirectory?, out IWispExecutionLog)`
helper alongside the existing `CreateSpawnExecutor` (don't modify the existing one — other tests
depend on its current "promotion disabled" behavior). Wire a real or fake `IWispExecutionLog` so
`sameShape.Count` can cross `EagerScheduledTaskPromotionThreshold` (2) within the test.

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~TryEagerPromote"`
Expected: FAIL (`entry.RiskTier` is always `null` today).

- [ ] **Step 3: Stamp `RiskTier` in `TryEagerPromoteAsync`**

Where the method already builds `fingerprints` via `WispToolFingerprints.Capture(record.DefinitionBody,
mcpToolDirectory)`, add:

```csharp
var riskTier = WispRiskClassifier.Classify(record.DefinitionBody, mcpToolDirectory);
```

and add `RiskTier: riskTier` to the `entry` record (the `SkillResource` built just above the
`AttachResourceAsync` call). No other change to this method — the eager path's threshold (2)
and mechanics stay exactly as they are; only the stamped field is new.

- [ ] **Step 4: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~TryEagerPromote"`
Expected: PASS.

- [ ] **Step 5: Run the full `RockBot.Wisp` test suite**

Run: `dotnet test --filter "FullyQualifiedName~RockBot.Wisp"`
Expected: PASS.

- [ ] **Step 6: Commit**

```bash
git add src/RockBot.Wisp/SpawnWispsExecutor.cs tests/RockBot.Wisp.Tests/SpawnWispsExecutorTests.cs
git commit -m "feat: stamp RiskTier on eagerly-promoted scheduled-task wisps"
```

---

### Task 4: Dream's success-mining pass becomes tier-aware

**Files:**
- Modify: `src/RockBot.Host/DreamService.cs` (`SelectWispSuccessCandidateGroups`,
  `ApplyWispSuccessPromotionsAsync`, and `RunWispSuccessAnalysisPassAsync`'s call site)
- Modify: `src/RockBot.Host.Abstractions/DreamOptions.cs` (new
  `ReadOnlyWispSuccessFrequencyThreshold`)
- Test: `tests/RockBot.Host.Tests/DreamServiceWispAnalysisTriggerTests.cs`,
  `tests/RockBot.Host.Tests/DreamServiceWispSuccessTests.cs`

**Interfaces:**
- Consumes: `WispRiskClassifier.Classify` (Task 2).
- Produces: nothing new downstream beyond `SkillResource.RiskTier` already covering it; this task
  changes *when* `ApplyWispSuccessPromotionsAsync` sets `Provisional: false` vs `true`, which
  Task 5 depends on (only a `Provisional: true, RiskTier: Mutating` resource is eligible for the
  approval flow).

- [ ] **Step 1: Write the failing tests for `SelectWispSuccessCandidateGroups`**

Add to `DreamServiceWispAnalysisTriggerTests.cs`:

```csharp
[TestMethod]
public void SelectGroups_ReadOnlyShapeBelowMutatingThreshold_StillSelectedAtReadOnlyThreshold()
{
    // One successful record (frequency=1) whose DefinitionBody classifies ReadOnly.
    var groups = DreamService.SelectWispSuccessCandidateGroups(
        recentRecords: [readOnlyRecord], allRecords: [readOnlyRecord],
        readOnlyThreshold: 1, mutatingThreshold: 3, directory: fakeDirectory, request: null);

    Assert.AreEqual(1, groups.Count);
}

[TestMethod]
public void SelectGroups_MutatingShapeBelowMutatingThreshold_NotSelected()
{
    // Two successful records (frequency=2) whose DefinitionBody classifies Mutating,
    // mutatingThreshold=3 — must NOT appear, proving the lower ReadOnly threshold can't leak
    // into the Mutating lane.
    var groups = DreamService.SelectWispSuccessCandidateGroups(
        recentRecords: [mutRecord1, mutRecord2], allRecords: [mutRecord1, mutRecord2],
        readOnlyThreshold: 1, mutatingThreshold: 3, directory: fakeDirectory, request: null);

    Assert.AreEqual(0, groups.Count);
}
```

This intentionally breaks every existing call site in this file that passes a single `threshold:`
— fixing those call sites is part of this step, not a follow-up: update each to pass
`readOnlyThreshold`/`mutatingThreshold` (existing tests that don't care about tiering pass the same
value for both, e.g. both `3`, to keep their original behavior and assertions unchanged).

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~DreamServiceWispAnalysisTriggerTests"`
Expected: compile error (signature doesn't exist yet).

- [ ] **Step 3: Change `SelectWispSuccessCandidateGroups`'s signature and filter**

```csharp
internal static IReadOnlyList<IGrouping<string, WispExecutionRecord>> SelectWispSuccessCandidateGroups(
    IReadOnlyList<WispExecutionRecord> recentRecords,
    IReadOnlyList<WispExecutionRecord> allRecords,
    int readOnlyThreshold,
    int mutatingThreshold,
    IMcpToolDirectory? directory,
    WispAnalysisTriggerRequest? request)
```

Inside the existing `.Where` predicate (and the `request.HasExplicitTargets` branch's own filter),
classify the group first — `WispRiskClassifier.Classify(group.Select(r => r.DefinitionBody)
.FirstOrDefault(b => !string.IsNullOrEmpty(b)), directory)` — then compare `g.Count()` against
`tier == WispRiskTier.ReadOnly ? readOnlyThreshold : mutatingThreshold` instead of the old single
`threshold`. Keep `g.All(r => r.Succeeded)` unchanged. This keeps the function pure/synchronous —
no new async call, per the design doc's own resolution of this exact question.

- [ ] **Step 4: Update `RunWispSuccessAnalysisPassAsync`'s call site**

```csharp
var readOnlyThreshold = Math.Max(1, _options.ReadOnlyWispSuccessFrequencyThreshold);
var mutatingThreshold = Math.Max(1, _options.WispSuccessFrequencyThreshold);
var groups = SelectWispSuccessCandidateGroups(records, allRecords, readOnlyThreshold, mutatingThreshold, _mcpToolDirectory, request);
```

- [ ] **Step 5: Add `DreamOptions.ReadOnlyWispSuccessFrequencyThreshold`**

```csharp
/// <summary>
/// Minimum successful executions of the same definition hash required before the success pass
/// considers a confirmed-read-only wisp shape (see WispRiskClassifier) a promotion candidate.
/// Deliberately lower than WispSuccessFrequencyThreshold (the mutating-tier bar) — see
/// design/wisp-risk-tiered-promotion.md.
/// </summary>
public int ReadOnlyWispSuccessFrequencyThreshold { get; set; } = 1;
```
Immediately after `WispSuccessFrequencyThreshold` (`DreamOptions.cs:612`).

- [ ] **Step 6: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~DreamServiceWispAnalysisTriggerTests"`
Expected: PASS, including every pre-existing test in the file (now passing the same value for
both new parameters where tiering wasn't the point of that test).

- [ ] **Step 7: Write the failing test for `ApplyWispSuccessPromotionsAsync`'s tier branch**

Add to `DreamServiceWispSuccessTests.cs`:

```csharp
[TestMethod]
public async Task ApplyPromotions_MutatingCandidate_AttachesProvisionalNotLive()
{
    // Same shape as the existing "AttachesNonProvisionalResourceToTargetSkill" test, but with a
    // Body whose steps classify Mutating (no directory, or a destructive tool).
    var attached = await DreamService.ApplyWispSuccessPromotionsAsync(
        store, [candidate], existingSkillNames, [promotion], NullLogger.Instance,
        CancellationToken.None, mcpToolDirectory: null);

    var entry = (await store.GetAsync("calendar/scan"))!.Manifest!.Single();
    Assert.IsTrue(entry.Provisional, "Mutating-tier candidates must not land live");
    Assert.AreEqual(WispRiskTier.Mutating, entry.RiskTier);
}
```

The existing `ApplyPromotions_AttachesNonProvisionalResourceToTargetSkill` test must keep passing
unchanged — its candidate's `Body` (`{"description":"x","steps":[]}`) has zero steps, which
`WispRiskClassifier` classifies `Mutating` per Task 2's own rule... **this is a real conflict to
resolve, not paper over**: either give that existing test's fixture a genuinely-read-only step (so
its "lands non-provisional" assertion stays meaningful under the new tier-aware rule), or make the
test's intent explicit by renaming/duplicating it with a classified-`ReadOnly` body. Resolve by
updating the existing test's fixture `body` to a real read-only single-step wisp rather than
leaving an empty-steps body silently relying on old, now-removed unconditional behavior.

- [ ] **Step 8: Branch `ApplyWispSuccessPromotionsAsync`'s attach on `RiskTier`**

At the point this method builds the `SkillResource`/`SkillResourceInput` for a `Wisp` promotion and
sets `Provisional: false` unconditionally (~lines 5529, 5536): compute
`var riskTier = WispRiskClassifier.Classify(candidate.Body, mcpToolDirectory);`, stamp
`RiskTier: riskTier` on the entry, and set `Provisional: riskTier == WispRiskTier.Mutating` (i.e.
`true` for Mutating, `false` for ReadOnly — inverse of today's always-`false`).

- [ ] **Step 9: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~DreamServiceWispSuccessTests"`
Expected: PASS.

- [ ] **Step 10: Run the full `RockBot.Host` test suite**

Run: `dotnet test --filter "FullyQualifiedName~RockBot.Host.Tests"`
Expected: PASS.

- [ ] **Step 11: Commit**

```bash
git add src/RockBot.Host/DreamService.cs src/RockBot.Host.Abstractions/DreamOptions.cs \
  tests/RockBot.Host.Tests/DreamServiceWispAnalysisTriggerTests.cs tests/RockBot.Host.Tests/DreamServiceWispSuccessTests.cs
git commit -m "feat: tier-aware thresholds and provisional attach in Dream's wisp success pass"
```

---

### Task 5: Provisional validation gates `Mutating` behind approval

**Files:**
- Modify: `src/RockBot.Host/DreamService.cs` (`RunProvisionalValidationPassAsync`'s
  `ProvisionalAction.Promote` case; constructor — new optional `IMessagePublisher?`/`AgentIdentity?`
  params mirroring `ReflexExecutor`'s pattern)
- Modify: `src/RockBot.Host.Abstractions/SkillResource.cs` (`AwaitingApproval`)
- Modify: `src/RockBot.UserProxy.Abstractions/UserProxyTopics.cs` (`ReflexApprovalRequested`)
- Create: `src/RockBot.UserProxy.Abstractions/ReflexApprovalRequestedEvent.cs`
- Modify: `src/RockBot.Host.Abstractions/DreamOptions.cs` (optional
  `ReadOnlyProvisionalSuccessThreshold`, my call from the design doc — default 1)
- Test: a new test file for `RunProvisionalValidationPassAsync`'s `Promote` branch (none exists
  today per the research pass — create `tests/RockBot.Host.Tests/ProvisionalValidationPromoteTests.cs`
  if a direct seam exists to call this method with fakes; if `RunProvisionalValidationPassAsync`
  isn't independently callable without constructing all of `DreamService`, test the tier branch via
  the smallest possible `DreamService` construction using the existing hand-written fakes from
  `DreamServiceWispSuccessTests.cs` — confirm which approach the existing file already supports
  before choosing)

**Interfaces:**
- Consumes: `SkillResource.RiskTier` (Task 2).
- Produces: `SkillResource.AwaitingApproval` (`bool`, default `false`) and
  `UserProxyTopics.ReflexApprovalRequested` + `ReflexApprovalRequestedEvent` — Task 6 (the UI side)
  subscribes to this broadcast.

- [ ] **Step 1: Write the failing tests**

```csharp
[TestMethod]
public async Task Promote_ReadOnlyTier_FlipsProvisionalFalse_NoBroadcast()
{
    // A ReadOnly-tier provisional resource that's cleared ProvisionalSuccessThreshold —
    // asserts Provisional becomes false, AwaitingApproval stays false, and the fake publisher
    // received zero calls.
}

[TestMethod]
public async Task Promote_MutatingTier_SetsAwaitingApprovalTrue_PublishesOnce()
{
    // A Mutating-tier provisional resource clearing the same threshold —
    // asserts Provisional stays true, AwaitingApproval becomes true, and the fake publisher
    // received exactly one publish to "cognition.reflex.approval.requested.{agent}".
}

[TestMethod]
public async Task Promote_MutatingTierAlreadyAwaitingApproval_DoesNotRePublish()
{
    // Same resource, but AwaitingApproval is already true going in (simulating a second
    // 12-hour cycle while a human hasn't acted yet) — asserts Provisional/AwaitingApproval
    // are unchanged and the fake publisher received zero calls this time. This is the
    // transition-guard — the single most important behavior in this task.
}

[TestMethod]
public async Task Promote_NullRiskTier_BehavesLikeReadOnly()
{
    // A pre-existing resource with RiskTier == null (legacy, created before this shipped)
    // clearing the threshold — asserts it flips Provisional false exactly as ReadOnly does,
    // never routed into AwaitingApproval. Review Focus item.
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~Promote_"`
Expected: FAIL / compile error.

- [ ] **Step 3: Add `AwaitingApproval` to `SkillResource`**

```csharp
/// <summary>
/// Set when a Mutating-tier wisp resource has cleared the normal statistical validation bar
/// but is withheld from going live pending an explicit human decision. Never set for
/// ReadOnly-tier or legacy (RiskTier == null) resources, which validate the existing
/// statistical way with no extra gate. See design/wisp-risk-tiered-promotion.md.
/// </summary>
public bool AwaitingApproval { get; init; } = false;
```

- [ ] **Step 4: Add the new topic and event**

```csharp
// UserProxyTopics.cs, beside ReflexFired:
/// <summary>A Mutating-tier wisp resource cleared validation and needs human sign-off
/// (<see cref="ReflexApprovalRequestedEvent"/>). No owning chat session, same family as
/// ReflexFired — see cognitive-tiers.md "Visibility" and design/wisp-risk-tiered-promotion.md.</summary>
public const string ReflexApprovalRequested = "cognition.reflex.approval.requested";
```

```csharp
// New file, ReflexApprovalRequestedEvent.cs:
public sealed record ReflexApprovalRequestedEvent(
    string SkillName, string Filename, string Description, int SuccessCount, DateTimeOffset RequestedAt);
```

- [ ] **Step 5: Branch the `Promote` case in `RunProvisionalValidationPassAsync`**

```csharp
case ProvisionalAction.Promote:
    if (resource.RiskTier == WispRiskTier.Mutating)
    {
        if (resource.AwaitingApproval)
            break; // already surfaced, nothing changes until a human acts (Task 8)

        var awaiting = resource with { AwaitingApproval = true };
        if (await _skillStore.UpdateResourceMetadataAsync(skillName, awaiting))
        {
            _logger.LogInformation(
                "DreamService: '{File}' on '{Skill}' cleared validation but is Mutating-tier — awaiting human approval",
                resource.Filename, skillName);
            await PublishApprovalRequestedAsync(skillName, resource, decision.SuccessCount, ct);
        }
        break;
    }

    var promotedEntry = (await RestampPromotedWispAsync(skillName, resource)) with { Provisional = false };
    if (await _skillStore.UpdateResourceMetadataAsync(skillName, promotedEntry))
    {
        promoted++;
        _logger.LogInformation(
            "DreamService: provisional validation — promoted '{File}' on '{Skill}' (successes={Successes})",
            resource.Filename, skillName, decision.SuccessCount);
    }
    break;
```

- [ ] **Step 6: Add the best-effort publish helper and new optional constructor params**

Mirror `ReflexExecutor`'s exact pattern (`IMessagePublisher? publisher = null, AgentIdentity?
agentIdentity = null`, both optional so every existing `DreamService` construction/test keeps
compiling unchanged):

```csharp
private async Task PublishApprovalRequestedAsync(string skillName, SkillResource resource, int successCount, CancellationToken ct)
{
    if (_publisher is null || _agentIdentity is null) return;
    try
    {
        var evt = new ReflexApprovalRequestedEvent(skillName, resource.Filename, resource.Description, successCount, DateTimeOffset.UtcNow);
        var envelope = evt.ToEnvelope<ReflexApprovalRequestedEvent>(source: _agentIdentity.Name);
        await _publisher.PublishAsync($"{UserProxyTopics.ReflexApprovalRequested}.{_agentIdentity.Name}", envelope, ct);
    }
    catch (Exception ex)
    {
        _logger.LogWarning(ex, "Failed to publish reflex approval request for {Skill}/{File}", skillName, resource.Filename);
    }
}
```

Add `IMessagePublisher? publisher = null, AgentIdentity? agentIdentity = null` to `DreamService`'s
constructor param list and store as `_publisher`/`_agentIdentity`. Wire the real instances at
`DreamService`'s DI registration site (wherever it's `AddHostedService`'d — find via the same
pattern `ReflexExecutor`'s own DI registration uses).

- [ ] **Step 7: (Optional, per the design doc's own "my call") Add `ReadOnlyProvisionalSuccessThreshold`**

```csharp
/// <summary>Distinct-session successes required to validate a confirmed-read-only provisional
/// wisp — lower than ProvisionalSuccessThreshold (the mutating-tier/legacy bar) per
/// design/wisp-risk-tiered-promotion.md.</summary>
public int ReadOnlyProvisionalSuccessThreshold { get; set; } = 1;
```
If implemented, thread it into whatever already supplies `successThreshold` to
`DecideProvisionalAction`'s caller, selected by the resource's `RiskTier` the same way Task 4's
`readOnlyThreshold`/`mutatingThreshold` split works. Skip this step (leave `ProvisionalSuccessThreshold`
uniform at 3) if the builder judges the extra option not worth the surface area yet — flag the
choice in the commit message either way.

- [ ] **Step 8: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~Promote_"`
Expected: PASS.

- [ ] **Step 9: Run the full `RockBot.Host` test suite**

Run: `dotnet test --filter "FullyQualifiedName~RockBot.Host.Tests"`
Expected: PASS.

- [ ] **Step 10: Commit**

```bash
git add src/RockBot.Host/DreamService.cs src/RockBot.Host.Abstractions/SkillResource.cs \
  src/RockBot.UserProxy.Abstractions/UserProxyTopics.cs src/RockBot.UserProxy.Abstractions/ReflexApprovalRequestedEvent.cs \
  src/RockBot.Host.Abstractions/DreamOptions.cs tests/RockBot.Host.Tests/ProvisionalValidationPromoteTests.cs
git commit -m "feat: gate Mutating-tier wisp validation behind a human-approval broadcast"
```

---

### Task 6: Approval decision channel — topics, DTO, outbound publish

**Files:**
- Modify: `src/RockBot.UserProxy.Abstractions/UserProxyTopics.cs` (`ReflexApprovalDecision`)
- Create: `src/RockBot.UserProxy.Abstractions/ReflexApprovalDecision.cs`
- Modify: `src/RockBot.UserProxy/UserProxyService.cs` (new `SendReflexApprovalDecisionAsync`)
- Test: `tests/RockBot.UserProxy.Tests/UserProxyServiceTests.cs` (extend; mirror whichever existing
  test covers `SendMcpAnswerAsync`/`SendFeedbackAsync`)

**Interfaces:**
- Produces: `UserProxyService.SendReflexApprovalDecisionAsync(ReflexApprovalDecision, CancellationToken)`
  — Task 7 (Blazor UI) calls this. `UserProxyTopics.ReflexApprovalDecision` — Task 8 (agent handler)
  subscribes to it.

- [ ] **Step 1: Write the failing test**

```csharp
[TestMethod]
public async Task SendReflexApprovalDecisionAsync_PublishesToExpectedTopic()
{
    var publisher = new TrackingPublisher(); // reuse the existing fake used for
                                               // SendFeedbackAsync/SendMcpAnswerAsync tests
    var service = BuildUserProxyService(publisher); // existing test helper
    var decision = new ReflexApprovalDecision("calendar/scan", "fanout.json", Approved: true);

    await service.SendReflexApprovalDecisionAsync(decision);

    Assert.AreEqual($"{UserProxyTopics.ReflexApprovalDecision}.{AgentNameUsedInTests}", publisher.LastTopic);
    var payload = publisher.LastEnvelope!.GetPayload<ReflexApprovalDecision>();
    Assert.AreEqual("calendar/scan", payload!.SkillName);
    Assert.IsTrue(payload.Approved);
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~SendReflexApprovalDecisionAsync"`
Expected: compile error.

- [ ] **Step 3: Add the topic and DTO**

```csharp
// UserProxyTopics.cs:
/// <summary>A human's decision on a pending reflex approval, published from the Blazor UI's
/// own outbound path — never from any agent-internal code. Deliberately not session-correlated,
/// unlike UserFeedback/McpAnswer: the Reflex Activity panel isn't scoped to one chat turn. See
/// design/wisp-risk-tiered-promotion.md.</summary>
public const string ReflexApprovalDecision = "user.reflex.approval.decision";
```

```csharp
// New file, ReflexApprovalDecision.cs:
public sealed record ReflexApprovalDecision(string SkillName, string Filename, bool Approved);
```

- [ ] **Step 4: Add `SendReflexApprovalDecisionAsync` to `UserProxyService`**

Mirror `SendMcpAnswerAsync`'s exact one-line shape (`UserProxyService.cs:421-430`), minus any
session-id logging field this message doesn't carry:

```csharp
public async Task SendReflexApprovalDecisionAsync(ReflexApprovalDecision decision, CancellationToken cancellationToken = default)
{
    var envelope = decision.ToEnvelope<ReflexApprovalDecision>(source: options.ProxyId);
    await publisher.PublishAsync($"{UserProxyTopics.ReflexApprovalDecision}.{options.AgentName}", envelope, cancellationToken);
    logger.LogInformation("Published reflex approval decision for {Skill}/{File}: approved={Approved}",
        decision.SkillName, decision.Filename, decision.Approved);
}
```

- [ ] **Step 5: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~SendReflexApprovalDecisionAsync"`
Expected: PASS.

- [ ] **Step 6: Run the full `RockBot.UserProxy` test suite**

Run: `dotnet test --filter "FullyQualifiedName~RockBot.UserProxy.Tests"`
Expected: PASS.

- [ ] **Step 7: Commit**

```bash
git add src/RockBot.UserProxy.Abstractions/UserProxyTopics.cs src/RockBot.UserProxy.Abstractions/ReflexApprovalDecision.cs \
  src/RockBot.UserProxy/UserProxyService.cs tests/RockBot.UserProxy.Tests/UserProxyServiceTests.cs
git commit -m "feat: add the reflex-approval-decision outbound publish path"
```

---

### Task 7: Reflex Activity panel — pending approvals state and UI

**Files:**
- Modify: `src/RockBot.UserProxy.Blazor/Services/ReflexActivityStateService.cs`
- Modify: `src/RockBot.UserProxy.Blazor/Services/ReflexActivityProxyService.cs`
- Modify: the Reflex Activity Razor page (`src/RockBot.UserProxy.Blazor/Pages/Consciousness.razor`)
- Test: `tests/RockBot.UserProxy.Blazor.Tests/ReflexActivityStateServiceTests.cs` (extend or create)

**Interfaces:**
- Consumes: `UserProxyTopics.ReflexApprovalRequested`/`ReflexApprovalRequestedEvent` (Task 5),
  `UserProxyService.SendReflexApprovalDecisionAsync` (Task 6).
- Produces: nothing further downstream — this is the UI leaf.

- [ ] **Step 1: Write the failing test**

```csharp
[TestMethod]
public void AddPending_ThenRemovePending_ReflectsInState()
{
    var state = new ReflexActivityStateService();
    var changed = 0;
    state.OnStateChanged += () => changed++;

    state.AddPending(new ReflexApprovalRequestedEvent("calendar/scan", "fanout.json", "desc", 3, DateTimeOffset.UtcNow));
    Assert.AreEqual(1, state.PendingApprovals.Count);
    Assert.AreEqual(1, changed);

    state.RemovePending("calendar/scan", "fanout.json");
    Assert.AreEqual(0, state.PendingApprovals.Count);
    Assert.AreEqual(2, changed);
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~AddPending_ThenRemovePending"`
Expected: compile error.

- [ ] **Step 3: Add the keyed pending-approvals store to `ReflexActivityStateService`**

```csharp
private readonly Dictionary<(string SkillName, string Filename), ReflexApprovalRequestedEvent> _pending = [];

public IReadOnlyCollection<ReflexApprovalRequestedEvent> PendingApprovals
{
    get { lock (_lock) return _pending.Values.ToList(); }
}

public void AddPending(ReflexApprovalRequestedEvent evt)
{
    lock (_lock) _pending[(evt.SkillName, evt.Filename)] = evt;
    OnStateChanged?.Invoke();
}

public void RemovePending(string skillName, string filename)
{
    lock (_lock) _pending.Remove((skillName, filename));
    OnStateChanged?.Invoke();
}
```

Deliberately a dictionary, not a bounded append-only list like `_events` — "awaiting approval" is
current state, not a historical log (see design doc Phase 5 / Task 5's transition guard, which
means this only ever receives one event per outstanding candidate, not a repeating stream).

- [ ] **Step 4: Subscribe `ReflexActivityProxyService` to the new topic**

Add a second subscription in `StartAsync`, alongside the existing `ReflexFired` one:

```csharp
var approvalTopic = $"{UserProxyTopics.ReflexApprovalRequested}.{options.Value.AgentName}";
_approvalSubscription = await subscriber.SubscribeAsync(
    approvalTopic, $"reflex-activity-approvals.{options.Value.ProxyId}", HandleApprovalRequestedAsync, cancellationToken);
```

with a `HandleApprovalRequestedAsync` mirroring the existing `HandleAsync`'s try/catch/parse shape,
calling `state.AddPending(evt)` instead of `state.Append(evt)`. Dispose the new subscription
alongside the existing one in `StopAsync`.

- [ ] **Step 5: Add the "Awaiting approval" section to the Razor page**

Between the existing "Dream cycle" control panel and the `Feed.Events` table, add a section
iterating `Feed.PendingApprovals`, rendering skill/filename/description/success-count, each row
with Approve/Reject buttons calling:

```csharp
private async Task ApproveAsync(ReflexApprovalRequestedEvent evt)
{
    await ProxyService.SendReflexApprovalDecisionAsync(new ReflexApprovalDecision(evt.SkillName, evt.Filename, Approved: true));
    Feed.RemovePending(evt.SkillName, evt.Filename); // optimistic — see design doc's noted v1 gap
    // for a second concurrent Blazor session's view
}

private async Task RejectAsync(ReflexApprovalRequestedEvent evt)
{
    await ProxyService.SendReflexApprovalDecisionAsync(new ReflexApprovalDecision(evt.SkillName, evt.Filename, Approved: false));
    Feed.RemovePending(evt.SkillName, evt.Filename);
}
```

- [ ] **Step 6: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~ReflexActivityStateServiceTests"`
Expected: PASS.

- [ ] **Step 7: Manually verify in the running Blazor UI**

Start the stack (or just `RockBot.UserProxy.Blazor` against a dev agent), confirm the
"Awaiting approval" section renders empty with no pending candidates and doesn't error.
(Exercising a real end-to-end approval requires Task 8 too — full verification happens there.)

- [ ] **Step 8: Commit**

```bash
git add src/RockBot.UserProxy.Blazor/Services/ReflexActivityStateService.cs \
  src/RockBot.UserProxy.Blazor/Services/ReflexActivityProxyService.cs \
  src/RockBot.UserProxy.Blazor/Pages/Consciousness.razor \
  tests/RockBot.UserProxy.Blazor.Tests/ReflexActivityStateServiceTests.cs
git commit -m "feat: render pending reflex approvals with Approve/Reject actions"
```

---

### Task 8: Agent-side approval handler

**Files:**
- Create: `src/RockBot.Agent/ReflexApprovalDecisionHandler.cs`
- Modify: `src/RockBot.Agent/Program.cs` (register the handler: `HandleMessage<>` + `SubscribeTo`)
- Test: `tests/RockBot.Agent.Tests/ReflexApprovalDecisionHandlerTests.cs`

**Interfaces:**
- Consumes: `UserProxyTopics.ReflexApprovalDecision`/`ReflexApprovalDecision` (Task 6),
  `ISkillStore.UpdateResourceMetadataAsync`/`RemoveResourceAsync` (existing), `SkillResource.PromotedBy`
  (new in this task).

- [ ] **Step 1: Write the failing tests**

```csharp
[TestMethod]
public async Task HandleAsync_Approved_FlipsProvisionalFalseAndTagsPromotedBy()
{
    var skillStore = new StubSkillStore(); // existing RockBot.Agent.Tests fake
    await skillStore.SaveAsync(new Skill("calendar/scan", "Scan", "# Scan", DateTimeOffset.UtcNow));
    await skillStore.AttachResourceAsync("calendar/scan", /* input for a provisional, AwaitingApproval resource */);
    var handler = new ReflexApprovalDecisionHandler(skillStore, NullLogger<ReflexApprovalDecisionHandler>.Instance);

    await handler.HandleAsync(new ReflexApprovalDecision("calendar/scan", "fanout.json", Approved: true), context: default!);

    var entry = (await skillStore.GetAsync("calendar/scan"))!.Manifest!.Single();
    Assert.IsFalse(entry.Provisional);
    Assert.IsFalse(entry.AwaitingApproval);
    Assert.AreEqual("human-approval", entry.PromotedBy);
}

[TestMethod]
public async Task HandleAsync_Rejected_RemovesResource()
{
    // Same setup; Approved: false — asserts GetAsync's manifest no longer contains the entry.
}

[TestMethod]
public async Task HandleAsync_ResourceAlreadyGone_DoesNotThrow()
{
    // No matching skill/resource at all — asserts HandleAsync completes without throwing
    // (Review Focus: a stale UI click after the resource was already resolved another way).
}
```

- [ ] **Step 2: Run tests to verify they fail**

Run: `dotnet test --filter "FullyQualifiedName~ReflexApprovalDecisionHandlerTests"`
Expected: compile error.

- [ ] **Step 3: Add `PromotedBy` to `SkillResource`**

```csharp
/// <summary>
/// How this resource earned trust outside the normal statistical count, or null when it
/// validated the ordinary way. Set to "human-approval" when a Mutating-tier candidate is
/// approved through the Reflex Activity panel. See design/wisp-risk-tiered-promotion.md.
/// </summary>
public string? PromotedBy { get; init; } = null;
```

- [ ] **Step 4: Implement `ReflexApprovalDecisionHandler`**

```csharp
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
```

- [ ] **Step 5: Register the handler in `Program.cs`**

Mirror the `UserFeedback` registration exactly (two calls, both required):

```csharp
agent.HandleMessage<ReflexApprovalDecision, ReflexApprovalDecisionHandler>();
// ...
agent.SubscribeTo($"{UserProxyTopics.ReflexApprovalDecision}.{agentName}");
```

Place both calls beside the existing `UserFeedback` pair for discoverability.

- [ ] **Step 6: Run tests to verify they pass**

Run: `dotnet test --filter "FullyQualifiedName~ReflexApprovalDecisionHandlerTests"`
Expected: PASS.

- [ ] **Step 7: Run the full `RockBot.Agent` test suite**

Run: `dotnet test --filter "FullyQualifiedName~RockBot.Agent.Tests"`
Expected: PASS.

- [ ] **Step 8: End-to-end manual verification**

With the full docker-compose stack up: force a Mutating-tier wisp candidate into
`AwaitingApproval=true` (easiest: lower `DreamOptions__ProvisionalSuccessThreshold` temporarily, or
seed a resource directly via the skill store), confirm it appears in the Reflex Activity panel's
"Awaiting approval" section, click Approve, confirm the resource flips non-provisional and the next
`ReflexToolCatalog` reconciliation registers it as a callable `reflex__<hash>` tool. Click Reject on
a second seeded candidate and confirm it disappears from the skill's manifest entirely.

- [ ] **Step 9: Commit**

```bash
git add src/RockBot.Agent/ReflexApprovalDecisionHandler.cs src/RockBot.Agent/Program.cs \
  src/RockBot.Host.Abstractions/SkillResource.cs tests/RockBot.Agent.Tests/ReflexApprovalDecisionHandlerTests.cs
git commit -m "feat: handle reflex approval decisions from the Blazor UI"
```

---

## Sequencing

**1 → 2 → {3, 4 in parallel} → 5 → 6 → {7, 8 in parallel, but 8's end-to-end step needs 7 done too}.**
Tasks 1–4 ship no end-user-visible behavior change beyond "some wisps now validate faster" and are
safe to land independently. Tasks 5–8 together are what actually makes the approval gate real —
land them as one coherent unit if doing a single final review pass, since Task 5 alone (publish
with nothing listening) and Tasks 6–7 alone (UI with nothing ever populating it) are each
individually inert.
