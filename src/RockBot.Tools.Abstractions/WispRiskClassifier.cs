using System.Text.Json;

namespace RockBot.Tools;

/// <summary>
/// How risky it is to promote a successful wisp without human review (#wisp-risk-tiered-promotion).
/// </summary>
public enum WispRiskTier
{
    /// <summary>Every step is a confirmed-safe, read-only, non-destructive MCP tool call.</summary>
    ReadOnly,

    /// <summary>At least one step isn't a confirmed-safe MCP tool call — the conservative default.</summary>
    Mutating
}

/// <summary>
/// Classifies a wisp's risk tier from its definition JSON (#wisp-risk-tiered-promotion). A wisp is
/// <see cref="WispRiskTier.ReadOnly"/> only when every step is a direct call to an MCP tool that
/// <see cref="IMcpToolDirectory"/> currently resolves with a confirmed read-only hint and no
/// destructive hint. Any doubt forces <see cref="WispRiskTier.Mutating"/>: an LLM-mode step, a
/// non-MCP gateway, an unresolvable tool, a missing or false read-only hint, a true destructive
/// hint, a wisp with no (qualifying) steps at all, or JSON that doesn't parse.
/// <para>
/// Parses the step JSON directly rather than reusing <see cref="WispToolFingerprints.References"/>,
/// which silently skips non-<c>mcp</c>-gateway steps — exactly the steps that must force
/// <see cref="WispRiskTier.Mutating"/> here.
/// </para>
/// </summary>
public static class WispRiskClassifier
{
    public static WispRiskTier Classify(string? definitionJson, IMcpToolDirectory? directory)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
            return WispRiskTier.Mutating;

        try
        {
            using var doc = JsonDocument.Parse(definitionJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("steps", out var steps)
                || steps.ValueKind != JsonValueKind.Array)
                return WispRiskTier.Mutating;

            var stepCount = 0;
            foreach (var step in steps.EnumerateArray())
            {
                stepCount++;
                if (!IsConfirmedSafeStep(step, directory))
                    return WispRiskTier.Mutating;
            }

            return stepCount > 0 ? WispRiskTier.ReadOnly : WispRiskTier.Mutating;
        }
        catch (JsonException)
        {
            return WispRiskTier.Mutating;
        }
    }

    /// <summary>
    /// One short, human-readable string per step of <paramref name="definitionJson"/>, for the
    /// Reflex Activity panel's approval card — so a human approving a Mutating-tier candidate can
    /// see what each step actually calls. Walks the same <c>steps</c> shape <see cref="Classify"/>
    /// does: an LLM-mode step is <c>"llm"</c>; a gateway step is <c>"{gateway}:{server}/{tool}"</c>
    /// (or <c>"{gateway}:{tool}"</c> without a server); anything unrecognisable is
    /// <c>"unknown"</c>. Returns an empty list when the JSON is missing, unparseable, or has no
    /// <c>steps</c> array.
    /// </summary>
    public static IReadOnlyList<string> SummarizeSteps(string? definitionJson)
    {
        if (string.IsNullOrWhiteSpace(definitionJson))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(definitionJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("steps", out var steps)
                || steps.ValueKind != JsonValueKind.Array)
                return [];

            var summaries = new List<string>();
            foreach (var step in steps.EnumerateArray())
                summaries.Add(SummarizeStep(step));
            return summaries;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string SummarizeStep(JsonElement step)
    {
        if (step.ValueKind != JsonValueKind.Object)
            return "unknown";

        if (GetString(step, "mode") is { } mode
            && string.Equals(mode, "llm", StringComparison.OrdinalIgnoreCase))
            return "llm";

        var gateway = GetString(step, "gateway");
        var tool = GetString(step, "tool");
        if (gateway is null || tool is null)
            return "unknown";

        var server = GetString(step, "server");
        return server is null ? $"{gateway}:{tool}" : $"{gateway}:{server}/{tool}";
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    /// <summary>
    /// Whether <paramref name="step"/> is, beyond doubt, a direct call to a confirmed read-only,
    /// non-destructive MCP tool. Anything short of that — wrong shape, wrong mode, wrong gateway,
    /// no directory, no resolution, no confirmed-safe hints — is not safe.
    /// </summary>
    private static bool IsConfirmedSafeStep(JsonElement step, IMcpToolDirectory? directory)
    {
        if (step.ValueKind != JsonValueKind.Object)
            return false;

        if (step.TryGetProperty("mode", out var mode)
            && mode.ValueKind == JsonValueKind.String
            && string.Equals(mode.GetString(), "llm", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!step.TryGetProperty("gateway", out var gateway)
            || gateway.ValueKind != JsonValueKind.String
            || !string.Equals(gateway.GetString(), "mcp", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!step.TryGetProperty("tool", out var toolProp)
            || toolProp.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(toolProp.GetString()))
            return false;

        if (directory is null)
            return false;

        var server = step.TryGetProperty("server", out var s) && s.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(s.GetString())
            ? s.GetString()
            : null;

        McpToolEntry? entry;
        try
        {
            entry = directory.Resolve(server, toolProp.GetString()!);
        }
        catch
        {
            return false;
        }

        return entry is not null && entry.ReadOnlyHint == true && entry.DestructiveHint != true;
    }
}
