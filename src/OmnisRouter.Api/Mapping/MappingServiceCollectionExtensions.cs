using OmnisRouter.Routing.Mapping;
using OmnisRouter.Upstream.Providers;

namespace OmnisRouter.Api.Mapping;

public static class MappingServiceCollectionExtensions
{
    public static IServiceCollection AddOmnisSlotMapping(this IServiceCollection services)
    {
        services.AddOmnisCompatibleUpstreams();
        services.AddSingleton<SlotMapStore>();
        services.AddSingleton(_ => new ProviderBench());
        services.AddSingleton(sp => new MappedChainWalker(new MappedCapabilityGuard(), sp.GetRequiredService<ProviderBench>()));
        return services;
    }
}
