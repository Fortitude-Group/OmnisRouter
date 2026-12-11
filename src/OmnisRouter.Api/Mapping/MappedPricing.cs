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
/// Anthropic-shaped usage reports <c>input_tokens</c> without them. Usage is normalised to the Anthropic
/// shape once, by wire kind, before any pricing, so cached tokens are counted once everywhere.
/// </para>
/// </summary>
internal static class MappedPricing
{
    public static decimal? CostUsd(ModelRef model, Usage usage, SlotMapSnapshot snapshot, IPricingBook pricing)
    {
        var normalised = Normalise(model, usage, snapshot);
        if (snapshot.Models.TryGetValue(model.ToString(), out var info)
            && info.InputUsdPerMTok is { } input && info.OutputUsdPerMTok is { } output)
        {
            var promptTokens = (decimal)normalised.InputTokens + normalised.CacheCreationTokens + normalised.CacheReadTokens;
            return (input * promptTokens + output * normalised.OutputTokens) / 1_000_000m;
        }

        return model.Provider.IsBuiltIn ? TrySnapshot(model, normalised, pricing) : null;
    }

    /// <summary>
    /// Usage in the Anthropic shape (input tokens exclude cache reads), which is what the pricing book
    /// expects. OpenAI-shaped usage has its cache reads taken out of the prompt count once.
    /// </summary>
    internal static Usage Normalise(ModelRef answeredBy, Usage usage, SlotMapSnapshot snapshot) =>
        PromptIncludesCacheReads(answeredBy, snapshot) && usage.CacheReadTokens > 0
            ? usage with { InputTokens = Math.Max(0, usage.InputTokens - usage.CacheReadTokens) }
            : usage;

    /// <summary>True when the provider speaks an OpenAI-shaped wire, whose prompt count includes cache reads.</summary>
    internal static bool PromptIncludesCacheReads(ModelRef model, SlotMapSnapshot snapshot)
    {
        var kind = snapshot.Endpoints.TryGetValue(model.Provider, out var endpoint) ? endpoint.Kind
            : model.Provider == ProviderId.OpenAI ? ProviderKind.OpenAI
            : model.Provider == ProviderId.OpenRouter ? ProviderKind.OpenRouter
            // The Gemini mapper never fills CacheReadTokens, so there is nothing to take out.
            : model.Provider == ProviderId.Gemini ? ProviderKind.Gemini
            : ProviderKind.Anthropic;
        return kind is ProviderKind.OpenAiCompatible or ProviderKind.OpenAI or ProviderKind.OpenRouter;
    }

    /// <summary>
    /// What the Claude model Claude Code asked for would have cost on the same usage, as reported by the
    /// model that actually answered.
    /// </summary>
    public static decimal? RequestedCostUsd(
        string requestedModel, ModelRef answeredBy, Usage usage, SlotMapSnapshot snapshot, IPricingBook pricing) =>
        TrySnapshot(
            new ModelRef(ProviderId.Anthropic, SlotParser.BaseModelId(requestedModel)),
            Normalise(answeredBy, usage, snapshot),
            pricing);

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
