using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>A user-added endpoint that speaks Anthropic Messages (DeepSeek, Kimi, GLM, ...).</summary>
public sealed class AnthropicCompatibleUpstreamClient : IUpstreamClient
{
    private const string AnthropicVersion = "2023-06-01";
    private readonly HttpClient _http;
    private readonly ProviderEndpoint _endpoint;

    public AnthropicCompatibleUpstreamClient(HttpClient http, ProviderEndpoint endpoint)
    {
        if (endpoint.Kind != ProviderKind.AnthropicCompatible)
        {
            throw new ArgumentException($"Expected an Anthropic-compatible endpoint, got {endpoint.Kind}.", nameof(endpoint));
        }

        _http = http;
        _http.BaseAddress = EndpointUri.Base(endpoint.BaseUrl);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _endpoint = endpoint;
    }

    public ProviderId Provider => _endpoint.Id;

    public Task<ChatResponse> SendAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        AnthropicWireTransport.SendAsync(_http, request, model, AnthropicVersion, m => ProviderAuth.Apply(m, _endpoint.Auth, credential.ApiKey), cancellationToken);

    public IAsyncEnumerable<NeutralStreamEvent> StreamAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        AnthropicWireTransport.StreamAsync(_http, request, model, AnthropicVersion, m => ProviderAuth.Apply(m, _endpoint.Auth, credential.ApiKey), cancellationToken);
}
