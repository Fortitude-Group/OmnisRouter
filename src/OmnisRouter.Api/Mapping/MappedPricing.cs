using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Api.Mapping;

/// <summary>
/// Prices a mapped request. User-added models use their per-million prices, with cache tokens charged
/// at the input rate, since these providers don't publish separate cache rates the router can rely on.
/// Built-ins use the pinned snapshot. Unknown prices are null, never guessed.
/// <para>
/// OpenAI-shaped usage reports <c>prompt_tokens</c> with the cached tokens already inside it (and the
/// mapper copies <c>cached_tokens</c> into <see cref="Usage.CacheReadTokens"/> as well), whereas
/// Anthropic-shaped usage reports <c>input_tokens</c> without them. The prompt is priced by wire kind so
/// cached tokens are counted once.
/// </para>
/// </summary>
internal static class MappedPricing
{
    public static decimal? CostUsd(ModelRef model, Usage usage, SlotMapSnapshot snapshot, IPricingBook pricing)
    {
        if (snapshot.Models.TryGetValue(model.ToString(), out var info)
            && info.InputUsdPerMTok is { } input && info.OutputUsdPerMTok is { } output)
        {
            var promptTokens = (decimal)usage.InputTokens + usage.CacheCreationTokens
                + (PromptIncludesCacheReads(model, snapshot) ? 0 : usage.CacheReadTokens);
            return (input * promptTokens + output * usage.OutputTokens) / 1_000_000m;
        }

        return model.Provider.IsBuiltIn ? TrySnapshot(model, usage, pricing) : null;
    }

    /// <summary>True when the provider speaks an OpenAI-shaped wire, whose prompt count includes cache reads.</summary>
    internal static bool PromptIncludesCacheReads(ModelRef model, SlotMapSnapshot snapshot)
    {
        var kind = snapshot.Endpoints.TryGetValue(model.Provider, out var endpoint) ? endpoint.Kind
            : model.Provider == ProviderId.OpenAI ? ProviderKind.OpenAI
            : model.Provider == ProviderId.OpenRouter ? ProviderKind.OpenRouter
            : ProviderKind.Anthropic;
        return kind is ProviderKind.OpenAiCompatible or ProviderKind.OpenAI or ProviderKind.OpenRouter;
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
