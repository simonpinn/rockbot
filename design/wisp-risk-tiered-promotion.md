# Wisp Risk Tiering: A Read-Only Fast Path and a Mutating Approval Gate

## Problem

Tracing a live daily-summary request tonight (Slack + mail + calendar + Trello, ending in a
`spawn_wisps` fan-out across all 12 lists on the "Daily" Trello board) surfaced why that wisp —
despite succeeding cleanly — will likely never become a reflex, the whole reason wisps exist
(`design/reflex-tools.md`'s own motivation: "every call to a skill that hasn't yet been promoted
pays the full cost of an LLM re-deriving a tool-call sequence it has already proven correct dozens
of times").

Two independent promotion paths exist today, and this run qualifies for neither, for unrelated
reasons:

- **Eager scheduled-task capture** (`SpawnWispsExecutor.TryEagerPromoteAsync`, gated by
  `record.SessionId.StartsWith(options.ScheduledTaskSessionPrefix)` — `"patrol/"`,
  `WispOptions.cs:45`). A live Blazor chat session is never `patrol/*`, so this path never sees it,
  regardless of how many times the identical shape succeeds there.
- **Dream's statistical mining pass** (`DreamService.RunWispSuccessAnalysisPassAsync`,
  `WispSuccessFrequencyThreshold = 3`, `DreamOptions.cs:612`). This path *is* already
  origin-agnostic — it groups by `ShapeHash` across every session, chat or otherwise — but this
  was the shape's first-ever run, so it sits at frequency 1 against a threshold of 3, and has to
  wait up to the dream cycle's lookback window for two more identical repeats before Dream's LLM
  call even considers it.

That second fact matters more than it first appears. Once a shape *does* cross that threshold,
Dream's pass does not land it provisional for further validation — it calls `SaveSkill` and marks
the resource **non-provisional immediately** (`skill-asset-promotion.md` Phase 3: "Marked
non-provisional because the dream pass operates on observed repetition"). `ReflexToolCatalog`'s
only gate is `Type == Wisp && !Provisional` — so the very next reconciliation cycle registers it
as a live, zero-LLM `reflex__<hash>` tool with **no human ever having looked at it**, regardless of
whether the wisp's steps only read data or also write/delete it.

`design/cognitive-tiers.md`'s trust principle already names the right axis for this kind of
decision — "review scales with how much new logic gets to run with nothing watching to catch a bad
call" — and uses it to justify a stricter, PR-gated bar for Python reflexes vs. Wisp's purely
statistical one, because Python is new logic and a Wisp "introduces no new logic — it replays a
sequence of calls through executors that were already trusted individually." That argument is
correct about *logic*, but it doesn't yet account for *effect*: two Wisps can both be "no new
logic, pure replay" and still have wildly different blast radii — one replays `list_cards`, the
other replays `delete_event`. `reflex-tools.md` Phase 4 already draws exactly this kind of
finer distinction one level up (Python gets a stricter numeric bar than Wisp, *and* a
human-fast-track lever, `RequestReflexTrial` / `PromotedBy: "user-request"`, because the thing
being trusted differs). This document applies that same reasoning one level down, inside Wisp
itself: a reflex that only ever reads should earn trust almost for free; a reflex that can write
or delete should still need a person to look at it once before it runs unattended forever.

## Goals

- Any successful wisp is a promotion candidate regardless of where it ran — chat loop, subagent,
  or scheduled task. The `patrol/`-only eager path and the slow, origin-blind-but-threshold-blind
  Dream path both get a real fast lane for low-risk patterns.
- A **read-only** wisp (every step provably calls an MCP tool annotated `ReadOnlyHint=true`,
  non-destructive) reaches reflex status almost immediately — first clean success is enough.
- A **mutating** wisp (anything that writes, deletes, or whose risk can't be determined
  statically) still earns the existing statistical bar, but then waits for an explicit human
  approval — surfaced in the Reflex Activity panel — before it is ever registered as a callable,
  zero-deliberation tool.
- The approval action reuses the trust-tagging convention Phase 4c already shipped
  (`SkillResource.PromotedBy`), rather than inventing a parallel one.
- No change to how a reflex, once live, executes, replays, fails, or gets repaired
  (`reflex-tools.md` Phases 1–3) — this only changes the bar for *getting* there.

## Non-goals

- Changing the eager `patrol/` path's existing threshold (2) for read-only wisps — already fast
  enough; this only adds the tier check and the approval branch it needs for mutating candidates.
- A general risk taxonomy beyond `ReadOnly`/`Mutating`. Two tiers match the two trust mechanisms
  available (statistical alone vs. statistical-then-human); a finer scale would have nothing
  different to do with the extra granularity.
- Retroactively re-gating resources already validated and live before this ships — consistent
  with both `reflex-tools.md`'s and `skill-asset-promotion.md`'s own Migration sections.
- Annotating MCP tools that don't have `ReadOnly`/`Destructive` set yet. Checked while scoping
  this: RockBot's own first-party servers already declare them —
  `src/McpServer.Trello/Tools/TrelloTools.cs`, `src/McpServer.Slack/Tools/SlackTools.cs`,
  `src/McpServer.Graph/Tools/{MailTools,CalendarTools,DriveTools,ContactsTools}.cs` all set
  `ReadOnly = true` on reads and `Destructive = true/false` on writes per-tool today (e.g.
  `list_cards`, `list_unread`, `list_messages` are each `ReadOnly = true`; `delete_event` is
  `Destructive = true`). The data already exists; it is simply never read past the MCP server
  boundary today. This document closes that gap, not the annotation gap.
- Touching Python-typed reflexes. `reflex-tools.md` Phase 4 already gives Python its own,
  separately-justified bar; this document is Wisp-only.
- Building a generalized "reject and never ask again" denylist. A rejected candidate is simply
  removed; if the pattern keeps recurring, Dream proposes it again later. Treated as acceptable
  friction, not a defect — see Risks.

## Constraints

- `ReflexToolCatalog.ReconcileOnceAsync`'s `Type == Wisp && !Provisional` gate
  (`reflex-tools.md` Phase 2) must stay the single source of truth for "is this live." Nothing
  here adds a second parallel gate it has to check — the approval mechanism only ever operates by
  setting `Provisional`.
- `SkillResource.PromotedBy` — **correction found during review**: `reflex-tools.md` Phase 4c,
  which first proposed this field (tagged `"user-request"` for a human-requested trial), is
  design-only — verified against the real `SkillResource` record, which has no such field today,
  and `cognitive-tiers.md`'s own status line already says as much ("Phase 4 in design"). This
  document introduces `PromotedBy` as new schema now (tagged `"human-approval"` here), in the same
  spirit Phase 4c sketched, not as reuse of shipped code. If Phase 4c ships later, the two tags
  should read as siblings ("a human, not a count, is why this is trusted") rather than assumed
  procedurally identical — see Risks.
- The real existing precedent for "a capability gated to a genuine human action" is `enablePromote`
  — a real `bool` constructor flag on `SkillTools` that gates `promote_skill_asset`
  (`skill-asset-promotion.md` Phase 2, actually shipped) — though verified during review that even
  *this* flag isn't passed `true` at the live-chat construction site today
  (`UserMessageHandler.cs:238` builds `SkillTools` with no promotion-related args at all, matching
  the Problem statement above: the chat loop has zero promotion tools right now). This document's
  approval path doesn't need that flag-gating pattern anyway: the approval decision never goes
  through `SkillTools`/LLM tool-calling at all — it's a direct Blazor-UI-to-agent message, handled
  by a plain message handler with no LLM anywhere in that path. That's a *stronger* attribution
  guarantee than a flag-gated tool call (no LLM decision in the loop to misfire), not a weaker
  one — see Phase 5.
- MCP tool read-only/destructive annotations are captured at the SDK boundary
  (`ModelContextProtocol.Core` 2.2.0 — confirmed in the installed package —
  `McpClientTool.ProtocolTool.Annotations.{ReadOnlyHint,DestructiveHint}`, both `bool?`) but are
  dropped immediately: `McpToolDefinition` (`src/RockBot.Tools.Mcp/McpToolDefinition.cs`) carries
  only `Name`/`Description`/`ParametersSchema`; `ToolRegistration`
  (`src/RockBot.Tools.Abstractions/ToolRegistration.cs`) and `McpToolEntry`
  (`src/RockBot.Tools.Abstractions/IMcpToolDirectory.cs`) carry no annotation fields either. This
  is new plumbing, not a lookup against data already flowing.
- A wisp step's `Mode` can be `Llm` (`WispStep.cs`: "wisp LLM interprets and executes with minimal
  context"), in which case `Gateway`/`Tool` are omitted entirely at authoring time — the step's
  real-world effect is decided fresh by a live LLM on every run, not fixed. Such a step cannot be
  statically classified at all; it must default to `Mutating`. (Whether a wisp containing an
  `Llm`-mode step is even sound to replay as a zero-LLM reflex today is a pre-existing question
  this document doesn't resolve — the conservative default is correct regardless of how that
  resolves.)
- Additive schema changes only (`CLAUDE.md`, "Persisted store schemas"): every new field on
  `SkillResource`/`WispExecutionRecord` is optional with a safe default, no store-version bump, no
  `ISchemaMigration`.

## Approaches considered

- **Statistical-only tiering.** Classify read-only vs. mutating, lower the threshold for
  read-only in both existing promotion paths, leave mutating's existing numeric bar untouched,
  add no new UI or human step. Simpler, but means a mutating wisp still goes live purely because a
  count was hit — the exact gap this document exists to close.
- **Human checkpoint for mutating, chosen.** Same classification and fast lane for read-only;
  additionally, a mutating candidate that clears the statistical bar sits in the Reflex Activity
  panel as "awaiting approval" until a human acts on it. Matches what Simon described that panel
  as being for, and keeps "nothing, human or LLM, watching a bad call run unattended"
  (`cognitive-tiers.md`'s trust principle) actually true for the one tier where it matters.

## Architecture overview

```
 WispExecutionRecord (any session: chat, subagent, patrol/*)
        │
        ▼
 WispRiskClassifier.Classify(definitionJson, IMcpToolDirectory)
        │
   ┌────┴─────────────────────────┐
   │                               │
   ▼ ReadOnly                      ▼ Mutating
 (every step: gateway=mcp,       (any non-mcp-gateway step, any
  mode=direct, tool resolves      llm-mode step, any step whose
  to ReadOnlyHint=true &&         tool is missing/ambiguous/
  DestructiveHint != true)        destructive annotations)
   │                               │
   ▼                               ▼
 Capture fast lane:             Capture: unchanged thresholds
 freq threshold lowered         (eager=2, dream=3), tagged
 (eager & dream paths),         RiskTier=Mutating
 lands live same as today         │
   │                               ▼
   │                        RunProvisionalValidationPassAsync:
   │                        distinct-session threshold met →
   │                        AwaitingApproval=true (NOT
   │                        Provisional=false)
   │                               │
   │                               ▼
   │                        cognition.reflex.approval.requested
   │                        → ReflexActivityProxyService →
   │                          Reflex Activity panel, new
   │                          "Awaiting approval" section
   │                               │
   │                       human clicks Approve / Reject
   │                               │
   │                 user.reflex.approval.decision (Blazor → agent)
   │                               │
   │                 ┌─────────────┴─────────────┐
   │                 ▼ Approve                    ▼ Reject
   │           Provisional=false            RemoveResourceAsync
   │           PromotedBy="human-approval"  (resource deleted;
   │                 │                       Dream may re-propose
   └─────────────────┤                       later if it recurs)
                      ▼
          ReflexToolCatalog's existing !Provisional
          reconciliation registers reflex__<hash>
```

## Phase 1 — Thread MCP read-only/destructive annotations to `IMcpToolDirectory`

### Where

The real pipeline, confirmed during review (corrects the file list below the original draft had):
`src/RockBot.Agent/McpBridge/McpBridgeService.cs` — `ComputeFingerprints` (~lines 1048-1064,
building `Dictionary<string,string> toolFingerprints` from the connected server's
`IReadOnlyList<McpClientTool>`) and its call site folding the result into a new `McpServerSummary`
(~lines 660-693); `src/RockBot.Tools.Mcp/McpServerSummary.cs` (the `ToolFingerprints` field this
mirrors); `src/RockBot.Tools.Mcp/McpToolDirectory.cs` (the `IMcpToolDirectory` implementation —
four separate places build a `McpToolEntry`, at roughly lines 19-20, 30-31, 42, and 50-51, each
needs the same new lookup `FingerprintOf` already gets); `src/RockBot.Tools.Abstractions/IMcpToolDirectory.cs`
(`McpToolEntry`'s own field list). `McpToolDefinition.cs` turned out not to be the live indexing
path at all (it backs a separate `McpGetServiceDetailsRequest`/response shape) — left untouched.

### Change

Confirmed via the installed `ModelContextProtocol.Core` 2.2.0 package (the version pinned in every
`.csproj` that references it): `McpClientTool.ProtocolTool.Annotations` is a nullable
`ToolAnnotations` with `bool? ReadOnlyHint`/`DestructiveHint`. So the exact read is
`tool.ProtocolTool?.Annotations?.ReadOnlyHint` / `...DestructiveHint`, defensive at both steps.

`McpServerSummary` gains two sibling dictionaries to the one it already has:

```csharp
public Dictionary<string, string> ToolFingerprints { get; init; } = [];   // existing
public Dictionary<string, bool> ToolReadOnlyHints { get; init; } = [];    // new
public Dictionary<string, bool> ToolDestructiveHints { get; init; } = []; // new
```

`ComputeFingerprints` grows a sibling loop over the same already-in-scope `tools` list, populating
the two new dictionaries only when the SDK actually returns a hint (absent key = unknown, same
"unknown stays distinguishable from false" rule `IMcpToolDirectory`'s own `Fingerprint` already
follows). The result threads into the `McpServerSummary with { ... }` at the existing call site
the same way `ToolFingerprints` does today. (A second, separate `McpServerSummary` construction at
~line 1607-1618 is an LLM-summary fallback path that doesn't set `ToolFingerprints` either today —
left exactly as inconsistent as it already is; not this phase's problem to fix.)

`McpToolEntry` gains the same two nullable fields (`bool? ReadOnlyHint`, `bool? DestructiveHint`).
`McpToolDirectory`'s four `McpToolEntry` construction sites each add a lookup into the resolved
`McpServerSummary`'s new dictionaries alongside the existing `FingerprintOf` call — same
null-when-absent shape, no new helper type needed beyond a `HintOf`-style sibling to the existing
`FingerprintOf`.

RockBot's own MCP servers already declare these per-tool (see Non-goals) — this phase is
plumbing only, no server-side annotation authoring needed for first-party tools. A third-party or
future server that never sets them resolves both hints `null`, which Phase 2's classifier treats
as "can't confirm read-only" — the safe default.

### Acceptance

- `IMcpToolDirectory.Resolve("trello", "list_cards")?.ReadOnlyHint` returns `true` against a live
  index of `McpServer.Trello` (which declares `ReadOnly = true` on that tool today).
- A tool with no declared annotations resolves both hints `null`, not `false` — "unknown" and
  "known non-destructive-read" must stay distinguishable.

## Phase 2 — `WispRiskClassifier`

### Where

New file in `src/RockBot.Tools.Abstractions/`, sibling to `WispToolFingerprints.cs` (confirmed
during review to live there, not in `RockBot.Tools` as the original draft guessed — same project
as `IMcpToolDirectory.cs` itself, and the same "works on raw JSON so code that can't reference
`RockBot.Wisp` can use it" rationale `WispToolFingerprints`'s own doc comment already states).

### Change

```csharp
public enum WispRiskTier { ReadOnly, Mutating }

public static class WispRiskClassifier
{
    public static WispRiskTier Classify(string? definitionJson, IMcpToolDirectory? directory);
}
```

Unlike `WispToolFingerprints.References`, which silently skips any step that isn't
`gateway: mcp`, this walks **every** step and returns `Mutating` as soon as any one of these holds
for any step:

- `mode == "llm"` (no fixed gateway/tool to verify at all — see Constraints).
- `gateway != "mcp"` (`Web`/`Script`/`A2A` — no annotation system exists for these backends).
- The step's `(server, tool)` doesn't resolve via `directory.Resolve`, or resolves with
  `ReadOnlyHint != true`, or `DestructiveHint == true`.

Only returns `ReadOnly` if every step individually clears that bar. A wisp with zero steps (should
not occur in practice, but) defaults to `Mutating` — absence of evidence isn't evidence of safety.

### Acceptance

- The Trello `list_cards` fan-out wisp traced tonight (all steps `gateway=mcp`, `mode=direct`,
  tools `list_boards`/`get_board`/`list_cards`, each `ReadOnly=true` in
  `McpServer.Trello`) classifies `ReadOnly`.
- A wisp with one `update_card`/`create_event`/`delete_event`-style step, or any `llm`-mode step,
  classifies `Mutating`.
- A wisp referencing a tool the directory can't currently resolve (server down, not indexed)
  classifies `Mutating`, not a thrown exception.

## Phase 3 — Tier-aware capture

### Where

`src/RockBot.Wisp/SpawnWispsExecutor.cs` (`TryEagerPromoteAsync`, ~line 248),
`src/RockBot.Host/DreamService.cs` (`RunWispSuccessAnalysisPassAsync`,
`SelectWispSuccessCandidateGroups`, ~lines 5274–5471), `src/RockBot.Host.Abstractions/DreamOptions.cs`
(~line 612), `src/RockBot.Host.Abstractions/SkillResource.cs`.

### Change

`SkillResource` gains one new field, additive like `ToolFingerprints` before it:

```csharp
/// <summary>
/// For Wisp resources: whether every step resolves to a confirmed read-only, non-destructive
/// MCP tool (<see cref="WispRiskClassifier"/>), computed once at capture time. Null for
/// non-wisp resources and for wisp resources captured before this field existed — treated as
/// Mutating by every downstream check, the safe default for an unclassified resource.
/// </summary>
public WispRiskTier? RiskTier { get; init; } = null;
```

Both capture sites compute `WispRiskClassifier.Classify(record.DefinitionBody, mcpToolDirectory)`
at the same point they already compute `WispToolFingerprints.Capture(...)`, and stamp it onto the
new `SkillResource`/`SkillResourceInput`.

- **`TryEagerPromoteAsync`**: unchanged for `ReadOnly` (existing `EagerScheduledTaskPromotionThreshold`
  = 2 already is the fast lane). For `Mutating`, unchanged capture mechanics too — it still attaches
  provisional at the same threshold; the tier tag is what changes Phase 4's behavior downstream.
- **`RunWispSuccessAnalysisPassAsync`/`SelectWispSuccessCandidateGroups`**: `SelectWispSuccessCandidateGroups`
  today filters with a single uniform `threshold` *during* grouping
  (`.Where(g => g.Count() >= threshold && g.All(r => r.Succeeded))`, `DreamService.cs:5446`) —
  classification must happen as part of that same predicate, not after, or a lower `ReadOnly`
  threshold passed in at the call site would let sub-threshold `Mutating` groups ride along
  through selection too, silently weakening "mutating still earns the existing bar" into "mutating
  earns whichever bar is lower." Concretely: classify each group from whichever record in it
  already carries a non-null `DefinitionBody` (the canonical-body dedup from
  `skill-asset-promotion.md` Phase 1 means at least one usually does, from the same `recent`
  records list already loaded for grouping — no new async fetch); a group with no record carrying
  a body classifies `Mutating` by the same "can't confirm → safe default" rule `WispRiskClassifier`
  already uses. Then the predicate becomes, per group: `tier == ReadOnly ? g.Count() >=
  readOnlyThreshold : g.Count() >= mutatingThreshold`, both checked against `g.All(Succeeded)` as
  today. Add `DreamOptions.ReadOnlyWispSuccessFrequencyThreshold` (my call: default **1** — first
  clean success is a candidate) alongside the existing `WispSuccessFrequencyThreshold` (unchanged
  default 3, now implicitly the *mutating* threshold). The behavioral change that actually
  matters, once a group survives this tier-aware selection: for a `Mutating`-tier group, stop
  landing it directly non-provisional. Attach it exactly the way the eager path already does —
  `Provisional=true`, tagged `RiskTier=Mutating` — so it enters the same Phase 4 approval flow
  regardless of which capture path found it. `ReadOnly`-tier groups keep today's "lands directly
  non-provisional" behavior, just reachable at a lower count.

### Acceptance

- A read-only wisp's shape succeeding once, in a live chat session, is captured as a validated
  (non-provisional) resource on Dream's next cycle — no `patrol/` prefix required.
- A mutating wisp's shape, wherever it runs, lands `Provisional=true, RiskTier=Mutating` once it
  clears its capture threshold — never directly live.

## Phase 4 — Tier-aware validation

### Where

`src/RockBot.Host/DreamService.cs` (`RunProvisionalValidationPassAsync`,
`DecideProvisionalAction`, ~lines 5721–6000), `src/RockBot.Host.Abstractions/SkillResource.cs`.

### Change

One more additive field:

```csharp
/// <summary>
/// Set when a Mutating-tier wisp resource has cleared the normal statistical validation bar
/// but is withheld from going live pending an explicit human decision (see
/// design/wisp-risk-tiered-promotion.md). Never set for ReadOnly-tier or non-wisp resources,
/// which validate the existing statistical way with no extra gate.
/// </summary>
public bool AwaitingApproval { get; init; } = false;
```

`DecideProvisionalAction`'s promote branch, once `distinctSuccessSessions >= ProvisionalSuccessThreshold`
would today set `Provisional=false`:

- `RiskTier == ReadOnly` (or `null`, non-wisp resources — unaffected by this document): unchanged —
  flips `Provisional=false` immediately. (Optional, my call: also add
  `ReadOnlyProvisionalSuccessThreshold`, default **1**, so an eager-captured read-only resource
  validates on its very next distinct-session success rather than waiting for 3 — Simon asked for
  "a low bar," and 3 is not that for a tier whose whole premise is "the worst case is a stale
  read.")
- `RiskTier == Mutating`: do **not** flip `Provisional`. The pass runs every cycle
  (`DreamOptions.CronSchedule`, default every 12h) and, with no change, would re-decide `Promote`
  and re-broadcast on every single cycle for as long as the candidate sits unapproved — there is
  no "already pending" value in today's `ProvisionalAction` enum to stop that. The fix is a guard,
  not a new field: check the resource's **current** `AwaitingApproval` value before acting: if
  already `true`, this cycle is a no-op for it (already surfaced, still waiting); only on the
  `false → true` transition does this set `AwaitingApproval=true` and publish the new broadcast
  (Phase 5). Leaves `Provisional=true` either way, so `ReflexToolCatalog`'s existing gate keeps it
  off the live tool list with zero changes to that class.

The existing failure-threshold removal logic (`ProvisionalFailureThreshold`) is untouched and
applies identically to both tiers — a mutating candidate that starts failing before anyone
approves it is pulled the same way any failing provisional resource already is.

### Acceptance

- A read-only resource validates on the same (or a lower, per the optional call above) bar as
  today, with no human step.
- A mutating resource that clears `ProvisionalSuccessThreshold` sits `Provisional=true,
  AwaitingApproval=true` — not registered as a reflex tool — until Phase 5's approval fires.
- A mutating resource that fails repeatedly before approval is pulled via the existing repair path
  (`reflex-tools.md` Phase 1), never silently promoted around it.

## Phase 5 — Reflex Activity approval workflow

### Where

`src/RockBot.UserProxy/UserProxyTopics.cs`, `src/RockBot.UserProxy.Blazor/Services/ReflexActivityProxyService.cs`
and `ReflexActivityStateService`, the Blazor page/component that renders the Reflex Activity panel,
a new handler in `src/RockBot.Agent/`.

### Change

**New topics** (`UserProxyTopics.cs`), following the existing split between "no owning session"
broadcasts (`cognition.*`, e.g. `ReflexFired`) and human-attributable actions (`user.*`):

```csharp
/// <summary>A Mutating-tier wisp resource cleared validation and needs human sign-off
/// (<see cref="ReflexApprovalRequestedEvent"/>). No owning chat session — see cognitive-tiers.md.</summary>
public const string ReflexApprovalRequested = "cognition.reflex.approval.requested";

/// <summary>A human's decision on a pending approval, sent from the Blazor UI
/// (<see cref="ReflexApprovalDecision"/>). Deliberately not session-correlated — the Reflex
/// Activity panel isn't scoped to any one chat turn — but its origin (published only from
/// Blazor's own outbound path, never synthesizable by the agent) is what makes it attributable
/// to a real human, the same guarantee Phase 4c's enableManualReflexPromotion gives a different
/// way.</summary>
public const string ReflexApprovalDecision = "user.reflex.approval.decision";
```

`ReflexActivityProxyService` gains a second subscription (alongside its existing `ReflexFired`
one) to `ReflexApprovalRequested.{AgentName}`. This is where it genuinely differs from the
`ReflexFired` side rather than mirroring it: `ReflexFired`'s list is deliberately an unbounded,
append-only activity log, because every firing is a distinct historical event worth keeping.
"Awaiting approval" is the opposite shape — it describes *current* state (what's outstanding right
now), and thanks to the Phase 4 transition guard each candidate broadcasts exactly once, so the UI
can't rely on repeated broadcasts to refresh anything. `PendingApprovals` on
`ReflexActivityStateService` is therefore a dictionary keyed by `(SkillName, Filename)` (or
`DefinitionHash`) — insert on `ReflexApprovalRequested`, remove when the human acts on it (see
below) — not a second append-only list.

The Reflex Activity panel gains an "Awaiting approval" section listing each pending candidate
(skill name, filename, description, a short rendering of its steps from `DefinitionBody`, success
count) with Approve/Reject actions. Clicking either publishes `ReflexApprovalDecision
{ SkillName, Filename, Approved }` from Blazor's existing outbound publish path (the same
mechanism `UserProxyService` already uses for `UserFeedback`/`McpAnswer` — a human action with no
session correlation needed here), and removes the entry from the local `PendingApprovals` map
immediately (optimistic — the backend is independently making the same resource no longer
`AwaitingApproval`/`Provisional` as appropriate). Good enough for the common case of one open
Blazor session; a second concurrent session's view going briefly stale until its own next action
is an acceptable v1 gap, not solved here.

A new agent-side handler subscribes to `ReflexApprovalDecision`:

- **Approve**: loads the resource via `ISkillStore`, sets `Provisional=false`,
  `AwaitingApproval=false`, `PromotedBy="human-approval"` (mirroring Phase 4c's `"user-request"`
  tagging exactly), saves. `ReflexToolCatalog`'s next reconciliation registers it.
- **Reject** (my call, open to revisiting at plan time): `RemoveResourceAsync` outright, same as a
  resource reaching `Escalated` in the repair path today. A human's explicit "no" is at least as
  strong a signal as repair's own escalation path; no denylist needed — if the shape keeps
  recurring, Dream proposes it fresh, which is acceptable friction (see Risks), not a defect.

### Acceptance

- A mutating candidate reaching `AwaitingApproval=true` appears in the Reflex Activity panel
  within one broadcast cycle, with no owning chat session required to see or act on it.
- Approving one flips `Provisional=false` and tags `PromotedBy="human-approval"`; the next
  `ReflexToolCatalog` reconciliation registers `reflex__<hash>` exactly as it would for any other
  newly-validated Wisp resource.
- Rejecting one removes it; a later recurrence of the identical shape is free to be re-proposed by
  Dream from scratch.
- No agent-internal code path can publish `ReflexApprovalDecision` itself — it only ever
  originates from Blazor's UI-triggered outbound publish.

## Sequencing & dependencies

| Phase | Depends on | Risk | Rough effort |
|---|---|---|---|
| 1. MCP annotation plumbing | None | Low — additive fields, data already exists at the source | Small |
| 2. `WispRiskClassifier` | 1 | Low — pure function, mirrors `WispToolFingerprints` | Small |
| 3. Tier-aware capture | 1, 2 | Low — reuses both existing capture sites' shape | Medium |
| 4. Tier-aware validation | 3 | Medium — changes `DecideProvisionalAction`'s promote branch | Medium |
| 5. Approval workflow | 4 | Medium — new UI section + new bidirectional topic pair | Medium |

Suggested order: **1 → 2 → 3 → 4 → 5.** Phases 1–2 ship no behavior change on their own (nothing
reads `RiskTier` yet) and are safe to land and verify independently.

## Risks and open questions

- **Classifier false negatives (safe direction).** A genuinely read-only tool with no annotations
  set (a third-party MCP server, say) classifies `Mutating` and pays the approval tax
  unnecessarily. Mitigation: this is the deliberately safe failure direction; closing it means
  annotating that server's tools, not loosening the classifier's default.
- **Classifier false positives (unsafe direction) — the one that actually matters.** A tool
  mis-annotated `ReadOnly=true` by whoever wrote its MCP server would sail through the fast lane
  wrongly. Mitigation: for RockBot's own first-party servers this is a code-review-time concern
  like any other attribute, not a new attack surface; a third-party server's annotations are
  already a trust decision made the moment it's added to `COMPOSE_PROFILES` at all.
  "Hint" in the MCP spec's own naming is a deliberate admission these are advisory, not enforced —
  worth remembering if this ever needs tightening later (e.g. requiring annotations only to be
  trusted from servers RockBot itself owns).
- **Reject has no memory, and resurfacing can be frequent, not just eventual.** Rejecting only
  calls `RemoveResourceAsync` on the `SkillResource` — it doesn't touch the underlying
  `WispExecutionRecord`s, which stay live in the 7-day window. `RunWispSuccessAnalysisPassAsync`
  skips its LLM call only when a *global* watermark (the newest timestamp across every wisp record
  in the window, not per-pattern) hasn't moved since the last cycle — so any unrelated wisp
  succeeding anywhere advances it, the pass re-runs, and a just-rejected shape is re-grouped and
  re-proposed again, potentially within the same 12-hour cycle rather than "weeks later." Explicitly
  decided (Simon, in review): no suppression marker for v1 — accept the frequent re-ask as the cost
  of staying simple, over adding a new rejected-shape-hash/cooldown store. Revisit if this proves
  noisy in practice.
- **`PromotedBy` becomes a two-valued field with asymmetric meaning** (`"user-request"` = skip the
  bar entirely on a witnessed trial; `"human-approval"` = the bar was already cleared, a human
  just had to confirm it). Both are "a human, not a count, is why this is trusted" — consistent at
  that level — but a future reader of the manifest should not assume they mean the same thing
  procedurally. Worth a one-line doc-comment distinguishing them on the field itself at
  implementation time.

## Migration

- No migration required. `RiskTier` and `AwaitingApproval` are both optional with safe defaults
  (`null` → treated as `Mutating`; `false`) — the tolerant deserializer absorbs them on every
  existing manifest with zero version bump, per this repo's own convention (CLAUDE.md).
- Resources already validated and live before this ships are not retroactively classified or
  re-gated — consistent with `reflex-tools.md`'s and `skill-asset-promotion.md`'s own precedent of
  never retroactively reprocessing history.

## Relationship to existing design docs

- **`reflex-tools.md`** — unchanged. `ReflexToolCatalog`'s registration gate, `ReflexExecutor`'s
  replay, and the repair/failure path (Phase 1) all keep working exactly as built; this document
  only changes what sets `Provisional` to `false` for a `Mutating`-tier Wisp, never how a reflex
  executes once registered.
- **`skill-asset-promotion.md`** — Phase 3 (the dream success pass) and Phase 5 (provisional
  validation) are the two places this document actually changes behavior; both keep their existing
  statistical mechanics for `ReadOnly` and add one branch for `Mutating`.
- **`cognitive-tiers.md`** — this document is the "trust scales with blast radius, not just with
  whether the logic is new" refinement its own trust-principle section implies but doesn't itself
  make, applied inside the one tier (`Wisp`) that section treats as uniformly low-risk today.
