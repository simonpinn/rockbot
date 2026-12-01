using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text;
using RockBot.Host;

namespace RockBot.Host.Tests;

/// <summary>
/// Exercises the workspace policy through a real <see cref="ClientPipeline"/>. The header
/// only matters if it survives to the HTTP boundary, so it is asserted on the
/// <see cref="HttpRequestMessage"/> the transport actually sends rather than on the
/// <see cref="PipelineRequest"/> the policy touched.
/// </summary>
[TestClass]
public sealed class AnthropicWorkspacePolicyTests
{
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? Captured { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Captured = request;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
        }
    }

    private static async Task<HttpRequestMessage> SendThroughAsync(
        params AnthropicWorkspacePolicy[] policies)
    {
        var handler = new CapturingHandler();
        var options = new ClientPipelineOptions
        {
            Transport = new HttpClientPipelineTransport(new HttpClient(handler))
        };
        foreach (var policy in policies)
            options.AddPolicy(policy, PipelinePosition.PerCall);

        var pipeline = ClientPipeline.Create(options);
        var message = pipeline.CreateMessage();
        message.Request.Method = "POST";
        message.Request.Uri = new Uri("https://api.anthropic.com/v1/chat/completions");
        message.Request.Content = BinaryContent.Create(
            BinaryData.FromString("""{"model":"m","messages":[]}"""));

        await pipeline.SendAsync(message);
        return handler.Captured!;
    }

    private static string? HeaderValue(HttpRequestMessage request, string name)
        => request.Headers.TryGetValues(name, out var values)
            ? string.Join(",", values)
            : null;

    [TestMethod]
    public async Task Policy_StampsTheWorkspaceHeaderOnTheWire()
    {
        var sent = await SendThroughAsync(new AnthropicWorkspacePolicy("wrkspc_abc123"));

        Assert.AreEqual("wrkspc_abc123", HeaderValue(sent, "anthropic-workspace-id"));
    }

    [TestMethod]
    public async Task Policy_ReplacesRatherThanAppendsWhenAppliedTwice()
    {
        // A retry re-runs the per-call pipeline over the same message. Add() would leave
        // "first,second" in the header and Anthropic would reject the malformed value.
        var sent = await SendThroughAsync(
            new AnthropicWorkspacePolicy("first"),
            new AnthropicWorkspacePolicy("second"));

        Assert.AreEqual("second", HeaderValue(sent, "anthropic-workspace-id"));
    }

    [TestMethod]
    [DataRow("https://api.anthropic.com/v1", true)]
    [DataRow("https://API.Anthropic.COM/v1", true)]
    [DataRow("https://eu.api.anthropic.com/v1", true)]
    [DataRow("https://openrouter.ai/api/v1", false)]
    [DataRow("http://ollama.default.svc.cluster.local:11434/v1", false)]
    // Host match, not substring: a proxy that merely mentions anthropic in its path is a
    // different server and must not be handed the workspace ID.
    [DataRow("https://gateway.internal/anthropic/v1", false)]
    [DataRow("https://api.anthropic.com.evil.test/v1", false)]
    [DataRow("not a url", false)]
    [DataRow(null, false)]
    public void IsAnthropicEndpoint_MatchesOnHostOnly(string? endpoint, bool expected)
        => Assert.AreEqual(expected, AnthropicWorkspacePolicy.IsAnthropicEndpoint(endpoint));
}
