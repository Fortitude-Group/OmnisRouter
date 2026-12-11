using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

public interface IUpstreamClientFactory
{
    IUpstreamClient Create(ProviderEndpoint endpoint);
}

/// <summary>Builds a client per user-added endpoint. HttpClient handlers are pooled by IHttpClientFactory.</summary>
public sealed class UpstreamClientFactory(IHttpClientFactory httpClients) : IUpstreamClientFactory
{
    public const string HttpClientName = "omnis-compatible";

    public IUpstreamClient Create(ProviderEndpoint endpoint) => endpoint.Kind switch
    {
        ProviderKind.OpenAiCompatible => new OpenAiCompatibleUpstreamClient(httpClients.CreateClient(HttpClientName), endpoint),
        ProviderKind.AnthropicCompatible => new AnthropicCompatibleUpstreamClient(httpClients.CreateClient(HttpClientName), endpoint),
        _ => throw new ArgumentException($"{endpoint.Kind} is not a user-added provider kind.", nameof(endpoint)),
    };
}

public static class CompatibleUpstreamServiceCollectionExtensions
{
    public static IServiceCollection AddOmnisCompatibleUpstreams(this IServiceCollection services)
    {
        services.AddHttpClient(UpstreamClientFactory.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(CreatePrimaryHandler);
        services.AddSingleton<IUpstreamClientFactory, UpstreamClientFactory>();
        services.AddSingleton<IModelDiscovery>(sp =>
            new ModelDiscovery(sp.GetRequiredService<IHttpClientFactory>().CreateClient(UpstreamClientFactory.HttpClientName)));
        return services;
    }

    /// <summary>
    /// The handler behind every user-added provider. Redirects aren't followed, so a provider's key
    /// header can never be carried on to a host the user didn't name.
    /// </summary>
    public static SocketsHttpHandler CreatePrimaryHandler() => new()
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(15),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 100,
        AllowAutoRedirect = false,
    };
}
