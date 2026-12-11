using OmnisRouter.Core.Model;

namespace OmnisRouter.Core.Routing;

/// <summary>Terminal outcome of a routed request, recorded in the decision log.</summary>
public enum RequestOutcome
{
    Success,
    UpstreamError,
    Cancelled,
}

/// <summary>
/// One persisted routing-decision record. Content-free by construction: it stores a non-reversible
/// <see cref="RequestHash"/>, never prompt or response text, and never keys (FR-014). Also used as the
/// EF entity by the store (which references Core), so Core stays a leaf project.
/// </summary>
public sealed record DecisionLogEntry
{
    public string Id { get; init; } = Guid.NewGuid().ToString("n");
    public string TenantId { get; init; } = "default";
    public DateTimeOffset Timestamp { get; init; }
    public string? SessionId { get; init; }

    /// <summary>Non-reversible hash of the request; NOT prompt content.</summary>
    public required string RequestHash { get; init; }
    public ClientFormat ClientFormat { get; init; }
    public int ClusterId { get; init; }

    public ProviderId ChosenProvider { get; init; }
    public required string ChosenModelId { get; init; }

    public double Confidence { get; init; }
    public double Top1Sim { get; init; }
    public double Top2Sim { get; init; }
    public double Margin { get; init; }

    public RoutingDecisionKind Decision { get; init; }
    public RoutingReason Reason { get; init; }
    public required string PolicyVersion { get; init; }

    public decimal EstCostUsd { get; init; }
    public decimal EstCostDeltaVsBigUsd { get; init; }
    public bool SessionPinApplied { get; init; }

    public RequestOutcome Outcome { get; init; } = RequestOutcome.Success;
    public int LatencyMs { get; init; }

    // Actual accounting, populated once the request completes. Null when no upstream call finished
    // (cancelled or upstream error). These are the truth the OmnisVigil savings ledger reports;
    // the Est* fields above are the pre-call decision estimate.
    public int? ActualInputTokens { get; init; }
    public int? ActualOutputTokens { get; init; }
    public int? ActualCacheCreationTokens { get; init; }
    public int? ActualCacheReadTokens { get; init; }

    /// <summary>Actual cost of the chosen model for this request, cache-aware, from the pinned snapshot.</summary>
    public decimal? ActualCostUsd { get; init; }

    /// <summary>Actual saving (negative = cheaper) vs the strongest candidate, priced on the same usage.</summary>
    public decimal? ActualCostDeltaVsBigUsd { get; init; }

    // Caller-supplied attribution labels, from the X-Omnis-* request headers. Content-free by
    // construction: these are short labels the router length-caps, never request content. Missing
    // means that dimension is unattributed.
    public string? TagProject { get; init; }
    public string? TagTeam { get; init; }
    public string? TagClientName { get; init; }
    public string? TagCommit { get; init; }
    public string? TagBranch { get; init; }

    // Slot mapping (spec 2026-12-11). Selection is "scored" (the scorer chose) or "mapped" (the user's
    // slot map chose). For mapped rows, MappedSavingUsd is the requested Claude model's price minus the
    // actual cost (positive = saved) and never feeds ActualCostDeltaVsBigUsd. FallbackTrail lists each
    // model tried and why it was skipped: model ids and status codes only, content-free.
    public string? Selection { get; init; }
    public string? RequestedModel { get; init; }
    public decimal? MappedSavingUsd { get; init; }
    public string? FallbackTrail { get; init; }

    // Cache-hygiene analysis, populated when analysis ran (all null otherwise). Content-free by
    // construction: a cause label, token counts, priced figures, and the pricing/FX stamp — never any
    // prompt bytes, diff, or key (spec 004, FR-013/FR-014). Cause and fix are stored as their wire
    // labels (strings) so Core stays a leaf project with no dependency on the analysis library.
    public string? CacheCause { get; init; }
    public bool? CacheAvoidable { get; init; }
    public int? CacheRecomputedTokens { get; init; }
    public decimal? CacheWasteGbp { get; init; }
    public string? CacheFixApplied { get; init; }
    public int? CacheSavedTokens { get; init; }
    public decimal? CacheSavedGbp { get; init; }
    public string? CachePricingVersion { get; init; }
    public string? CacheFxDate { get; init; }
    public decimal? CacheUsdGbp { get; init; }
    public bool? CacheShadowPrice { get; init; }
}

/// <summary>Filter for exporting the decision log.</summary>
public sealed record DecisionQuery
{
    public string TenantId { get; init; } = "default";
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? To { get; init; }
    public int? ClusterId { get; init; }
    public RoutingDecisionKind? Decision { get; init; }
    public ProviderId? Provider { get; init; }
    public int Limit { get; init; } = 10_000;
    public string? Cursor { get; init; }
}
