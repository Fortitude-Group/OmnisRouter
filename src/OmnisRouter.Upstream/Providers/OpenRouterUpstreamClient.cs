using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>Options for <see cref="OpenRouterUpstreamClient"/>.</summary>
public sealed record OpenRouterUpstreamOptions
{
    public string BaseUrl { get; init; } = "https://openrouter.ai/api/v1/";
}

/// <summary>
/// OpenRouter upstream client. OpenRouter speaks the OpenAI Chat Completions wire format, so this
/// reuses the OpenAI request/response/stream mappers and differs only in provider identity + base URL.
/// </summary>
public sealed class OpenRouterUpstreamClient : IUpstreamClient
{
    private readonly HttpClient _httpClient;

    public OpenRouterUpstreamClient(HttpClient httpClient, OpenRouterUpstreamOptions options)
    {
        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri(options.BaseUrl);
    }

    public ProviderId Provider => ProviderId.OpenRouter;

    public Task<ChatResponse> SendAsync(
        ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        OpenAiWireTransport.SendAsync(
            _httpClient, request, model, m => m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey), cancellationToken);

    public IAsyncEnumerable<NeutralStreamEvent> StreamAsync(
        ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        OpenAiWireTransport.StreamAsync(
            _httpClient, request, model, m => m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey), cancellationToken);
}

/// <summary>DI registration for the OpenRouter upstream client.</summary>
public static class OpenRouterServiceCollectionExtensions
{
    public static IServiceCollection AddOmnisOpenRouterUpstream(
        this IServiceCollection services, Action<OpenRouterUpstreamOptions>? configureOptions = null)
    {
        var options = new OpenRouterUpstreamOptions();
        configureOptions?.Invoke(options);
        services.AddSingleton(options);

        services.AddHttpClient<IUpstreamClient, OpenRouterUpstreamClient>(client =>
            {
                client.BaseAddress = new Uri(options.BaseUrl);
                client.Timeout = Timeout.InfiniteTimeSpan;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 100,
            });

        return services;
    }
}
