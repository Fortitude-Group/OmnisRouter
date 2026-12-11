using Microsoft.EntityFrameworkCore;
using OmnisRouter.Core.Model;
using OmnisRouter.Routing;
using OmnisRouter.Store;

namespace OmnisRouter.Api.Mapping;

public sealed record MappedModelInfo(decimal? InputUsdPerMTok, decimal? OutputUsdPerMTok, ModelCapabilities? Capabilities);

public sealed record SlotMapSnapshot(
    IReadOnlyDictionary<ProviderId, ProviderEndpoint> Endpoints,
    IReadOnlyDictionary<string, MappedModelInfo> Models,
    IReadOnlyDictionary<ClaudeSlot, IReadOnlyList<ModelRef>> Chains)
{
    public static SlotMapSnapshot Empty { get; } = new(
        new Dictionary<ProviderId, ProviderEndpoint>(),
        new Dictionary<string, MappedModelInfo>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<ClaudeSlot, IReadOnlyList<ModelRef>>());
}

/// <summary>
/// In-memory copy of the providers, models and slot chains, so the request path never queries the
/// store. Reloaded at startup and after every management write.
/// </summary>
public sealed class SlotMapStore(RoutingDefaults defaults)
{
    internal const string Tenant = "default";

    private const ModelCapabilities AnthropicCapabilities =
        ModelCapabilities.Vision | ModelCapabilities.Tools | ModelCapabilities.ParallelTools | ModelCapabilities.StrictSchema
        | ModelCapabilities.PromptCachePin | ModelCapabilities.Thinking | ModelCapabilities.Streaming;

    private volatile SlotMapSnapshot _current = SlotMapSnapshot.Empty;

    public SlotMapSnapshot Current => _current;

    public async Task ReloadAsync(OmnisRouterDbContext db, CancellationToken ct)
    {
        var endpoints = (await db.ProviderEndpoints.AsNoTracking().Where(p => p.TenantId == Tenant).ToListAsync(ct))
            .ToDictionary(r => r.Id, r => r.ToEndpoint());
        var models = (await db.ProviderModels.AsNoTracking().Where(m => m.TenantId == Tenant).ToListAsync(ct))
            .ToDictionary(
                m => $"{m.ProviderId}/{m.ModelId}",
                m => new MappedModelInfo(m.InputUsdPerMTok, m.OutputUsdPerMTok, m.Capabilities),
                StringComparer.OrdinalIgnoreCase);
        var chains = (await db.SlotMapEntries.AsNoTracking().Where(s => s.TenantId == Tenant).ToListAsync(ct))
            .GroupBy(s => s.Slot)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ModelRef>)g.OrderBy(s => s.Position)
                    .Select(s => ToModelRef(s.ProviderId, s.ModelId, endpoints, models))
                    .ToList());

        _current = new SlotMapSnapshot(endpoints, models, chains);
    }

    private ModelRef ToModelRef(
        ProviderId provider, string modelId,
        IReadOnlyDictionary<ProviderId, ProviderEndpoint> endpoints,
        IReadOnlyDictionary<string, MappedModelInfo> models)
    {
        var catalogued = defaults.CandidatePool.FirstOrDefault(m =>
            m.Provider == provider && string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        if (catalogued is not null)
        {
            return catalogued;
        }

        var capabilities =
            models.TryGetValue($"{provider}/{modelId}", out var info) && info.Capabilities is { } own ? own
            : endpoints.TryGetValue(provider, out var endpoint) ? endpoint.Capabilities
            : provider == ProviderId.Anthropic ? AnthropicCapabilities
            : ModelCapabilities.Streaming | ModelCapabilities.Tools;

        return new ModelRef(provider, modelId) { Capabilities = capabilities };
    }
}
