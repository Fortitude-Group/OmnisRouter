using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Api.Mapping;

/// <summary>
/// Prices a mapped request. User-added models use their per-million prices, with cache tokens charged
/// at the input rate, since these providers don't publish separate cache rates the router can rely on.
/// Built-ins use the pinned snapshot. Unknown prices are null, never guessed.
/// </summary>
internal static class MappedPricing
{
    public static decimal? CostUsd(ModelRef model, Usage usage, SlotMapSnapshot snapshot, IPricingBook pricing)
    {
        if (snapshot.Models.TryGetValue(model.ToString(), out var info)
            && info.InputUsdPerMTok is { } input && info.OutputUsdPerMTok is { } output)
        {
            var promptTokens = (decimal)usage.InputTokens + usage.CacheCreationTokens + usage.CacheReadTokens;
            return (input * promptTokens + output * usage.OutputTokens) / 1_000_000m;
        }

        return model.Provider.IsBuiltIn ? TrySnapshot(model, usage, pricing) : null;
    }

    /// <summary>What the Claude model Claude Code asked for would have cost on the same usage.</summary>
    public static decimal? RequestedCostUsd(string requestedModel, Usage usage, IPricingBook pricing) =>
        TrySnapshot(new ModelRef(ProviderId.Anthropic, SlotParser.BaseModelId(requestedModel)), usage, pricing);

    private static decimal? TrySnapshot(ModelRef model, Usage usage, IPricingBook pricing)
    {
        try
        {
            return pricing.EstimateUsd(model, usage);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }
}
