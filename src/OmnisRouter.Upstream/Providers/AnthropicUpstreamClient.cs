using System.Text.Json;
using System.Text.Json.Serialization;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>
/// Anthropic Messages upstream wire client: builds the Anthropic request from the neutral
/// <see cref="ChatRequest"/> for the chosen model, and parses the Anthropic response/SSE stream back
/// into the neutral model. Auth is <c>x-api-key</c> + <c>anthropic-version</c> (not a Bearer token —
/// see research.md R2/R3). See research.md R3 — the streaming path uses ResponseHeadersRead and is
/// never retried (a retry after headers-read would resend the prompt and double-charge).
/// </summary>
public sealed class AnthropicUpstreamClient : IUpstreamClient
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _httpClient;
    private readonly string _anthropicVersion;

    public AnthropicUpstreamClient(HttpClient httpClient, AnthropicUpstreamOptions options)
    {
        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(options.BaseUrl);
        _anthropicVersion = options.AnthropicVersion;
    }

    public ProviderId Provider => ProviderId.Anthropic;

    public Task<ChatResponse> SendAsync(
        ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        AnthropicWireTransport.SendAsync(
            _httpClient, request, model, _anthropicVersion, m => m.Headers.Add("x-api-key", credential.ApiKey), cancellationToken);

    public IAsyncEnumerable<NeutralStreamEvent> StreamAsync(
        ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        AnthropicWireTransport.StreamAsync(
            _httpClient, request, model, _anthropicVersion, m => m.Headers.Add("x-api-key", credential.ApiKey), cancellationToken);
}
