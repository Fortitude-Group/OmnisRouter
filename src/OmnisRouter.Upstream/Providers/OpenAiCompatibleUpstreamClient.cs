using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>A user-added endpoint that speaks OpenAI Chat Completions (Groq, NIM, Ollama, ...).</summary>
public sealed class OpenAiCompatibleUpstreamClient : IUpstreamClient
{
    private readonly HttpClient _http;
    private readonly ProviderEndpoint _endpoint;

    public OpenAiCompatibleUpstreamClient(HttpClient http, ProviderEndpoint endpoint)
    {
        if (endpoint.Kind != ProviderKind.OpenAiCompatible)
        {
            throw new ArgumentException($"Expected an OpenAI-compatible endpoint, got {endpoint.Kind}.", nameof(endpoint));
        }

        _http = http;
        _http.BaseAddress = EndpointUri.Base(endpoint.BaseUrl);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _endpoint = endpoint;
    }

    public ProviderId Provider => _endpoint.Id;

    public Task<ChatResponse> SendAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        OpenAiWireTransport.SendAsync(_http, request, model, m => ProviderAuth.Apply(m, _endpoint.Auth, credential.ApiKey), cancellationToken);

    public IAsyncEnumerable<NeutralStreamEvent> StreamAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        OpenAiWireTransport.StreamAsync(_http, request, model, m => ProviderAuth.Apply(m, _endpoint.Auth, credential.ApiKey), cancellationToken);
}
