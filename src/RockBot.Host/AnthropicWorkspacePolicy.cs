using System.ClientModel.Primitives;

namespace RockBot.Host;

/// <summary>
/// Stamps outgoing requests with the <c>anthropic-workspace-id</c> header Anthropic requires
/// when the API key is a personal key rather than one pinned to a single workspace.
/// </summary>
/// <remarks>
/// <para>
/// A personal API key (tied to the user, not to one workspace — regardless of which
/// workspace was selected in the Console when it was created) is rejected by Anthropic's
/// OpenAI-compatible endpoint with <c>"This API key is not scoped to a workspace..."</c>
/// unless every request carries this header. A dedicated workspace (service-account) key
/// needs nothing extra, so the header is sent only when a workspace ID is configured.
/// </para>
/// <para>
/// Gated on <see cref="IsAnthropicEndpoint"/>, mirroring <see cref="OpenRouterAttributionPolicy"/>,
/// so the header is sent only to Anthropic, never to an unrelated OpenAI-compatible provider
/// that might reject an unrecognised header.
/// </para>
/// </remarks>
public sealed class AnthropicWorkspacePolicy(string workspaceId) : PipelinePolicy
{
    private const string WorkspaceHeader = "anthropic-workspace-id";

    public override void Process(
        PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Apply(message);
        ProcessNext(message, pipeline, currentIndex);
    }

    public override async ValueTask ProcessAsync(
        PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        Apply(message);
        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
    }

    private void Apply(PipelineMessage message)
    {
        var request = message.Request;
        if (request is null) return;

        // Set, not Add: a retried message runs the per-call pipeline again, and Add would
        // append a second value rather than replace the existing one.
        request.Headers.Set(WorkspaceHeader, workspaceId);
    }

    /// <summary>
    /// True when <paramref name="endpoint"/> is served by Anthropic directly, i.e. the host
    /// is <c>api.anthropic.com</c> or a subdomain of it.
    /// </summary>
    /// <remarks>
    /// Matched on the host rather than a substring of the whole URL for the same reason as
    /// <see cref="OpenRouterAttributionPolicy.IsOpenRouterEndpoint(Uri)"/>: a proxy or gateway
    /// that merely mentions "anthropic" in its path is a different server.
    /// </remarks>
    public static bool IsAnthropicEndpoint(string? endpoint)
        => Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && IsAnthropicEndpoint(uri);

    /// <inheritdoc cref="IsAnthropicEndpoint(string?)"/>
    public static bool IsAnthropicEndpoint(Uri uri)
    {
        var host = uri.Host;
        return host.Equals("api.anthropic.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".api.anthropic.com", StringComparison.OrdinalIgnoreCase);
    }
}
