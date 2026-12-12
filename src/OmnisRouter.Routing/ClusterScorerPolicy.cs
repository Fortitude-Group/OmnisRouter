using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;
using OmnisRouter.Routing.Model;

namespace OmnisRouter.Routing;

/// <summary>Tunable knobs for <see cref="ClusterScorerPolicy"/> (calibrated offline — see research.md R4).</summary>
public sealed record ClusterScorerOptions
{
    /// <summary>Temperature for the softmax over negative cosine distances.</summary>
    public double Temperature { get; init; } = 0.15;

    /// <summary>
    /// Escalate to the strong default when top-1 confidence falls below this floor. Calibrated to
    /// 0.20 for the shipped k=8 bge-small model (softmax-over-k confidence concentrates lower as k
    /// grows); re-fit against held-out data per docs/calibration.md when k or the embedder changes.
    /// </summary>
    public double ConfidenceFloor { get; init; } = 0.20;

    /// <summary>Output-token estimate used for cost math when the request sets no max.</summary>
    public int DefaultOutputTokensEstimate { get; init; } = 512;
}

/// <summary>
/// v1 routing policy: embed the prompt → nearest centroid (cosine) → temperature-scaled softmax
/// confidence → cheapest capable candidate from the cluster's policy row, escalating to the strong
/// default when confidence is below the floor. Honors (in priority order) reasoning-continuity pins
/// (a prior thinking signature forces its origin model), then session pins (warm cache), then the
/// capability guard (skips candidates that can't serve the request). Every decision carries a full
/// receipt stamped with the routing model's <c>policy_version</c> (research.md R4).
/// </summary>
public sealed class ClusterScorerPolicy(
    IEmbedder embedder,
    RoutingModel model,
    IPricingBook pricing,
    ClusterScorerOptions options,
    ICapabilityGuard? guard = null,
    ISessionPinner? pinner = null)
    : IRoutingPolicy
{
    public string Name => "cluster-scorer";

    public ModelDecision Decide(ChatRequest request, RoutingContext context, RoutingOverride? overrides = null)
    {
        var text = ExtractRoutingText(request);
        var vector = embedder.Embed(text);
        var (top1, top1Sim, top2Sim) = NearestCentroids(vector);
        var confidence = SoftmaxTop1Confidence(vector, top1);

        var estInputTokens = EstimateInputTokens(text);
        var estOutputTokens = request.MaxTokens ?? options.DefaultOutputTokensEstimate;

        var poolByKey = context.CandidatePool.ToDictionary(m => (m.Provider, m.ModelId));

        // Guard-filtered, cost-ranked alternatives the operator can actually reach.
        var alternatives = new List<Alternative>();
        ModelRef? strongest = null;
        double strongestQuality = double.NegativeInfinity;
        foreach (var candidate in model.Clusters[top1].Candidates)
        {
            if (!poolByKey.TryGetValue((candidate.Provider, candidate.ModelId), out var modelRef))
            {
                continue;
            }

            if (guard?.Check(request, modelRef) is { Allowed: false }) // candidate can't serve this request
            {
                continue;
            }

            var cost = pricing.EstimateUsd(modelRef, estInputTokens, estOutputTokens);
            alternatives.Add(new Alternative(modelRef, candidate.PredictedQuality, cost, 0m));
            if (candidate.PredictedQuality > strongestQuality)
            {
                strongestQuality = candidate.PredictedQuality;
                strongest = modelRef;
            }
        }

        // OmnisVigil policy overrides (optional): tighten the confidence floor and restrict the
        // reachable models to an allow-list. The allow-list filters the cluster candidates; if none
        // survive, the empty set makes Select escalate to an allowed target instead.
        var effectiveFloor = overrides?.ConfidenceFloor ?? options.ConfidenceFloor;
        var allowed = overrides?.AllowedModelKeys;
        // Null means no list is in force; an empty set is a list that allows nothing.
        var allowlistActive = allowed is not null;
        if (allowlistActive)
        {
            alternatives = alternatives.Where(a => allowed!.Contains(ModelKey(a.Model))).ToList();
            strongest = null;
            strongestQuality = double.NegativeInfinity;
            foreach (var alt in alternatives)
            {
                if (alt.PredictedQuality > strongestQuality)
                {
                    strongestQuality = alt.PredictedQuality;
                    strongest = alt.Model;
                }
            }
        }

        var escalationTarget = ResolveEscalationTarget(
            request, context, allowed, allowlistActive, strongest, estInputTokens, estOutputTokens);

        var sessionKey = pinner?.ResolveKey(request, context.TenantId);
        var (chosen, decisionKind, reason, pinApplied, pinReason) =
            Select(request, context, alternatives, confidence, top1, sessionKey, effectiveFloor, escalationTarget, allowed);

        var chosenCost = pricing.EstimateUsd(chosen, estInputTokens, estOutputTokens);
        var strongestCost = strongest is null ? chosenCost : pricing.EstimateUsd(strongest, estInputTokens, estOutputTokens);
        var withDeltas = alternatives.Select(a => a with { EstCostDeltaUsd = a.EstCostUsd - chosenCost }).ToList();

        // Non-fatal capability degradation on the chosen model surfaces as a receipt notice.
        var notice = guard?.Check(request, chosen);
        var capabilityNotice = notice is { Allowed: true, Fatal: false, Code: { } code } ? code : null;

        return new ModelDecision
        {
            Chosen = chosen,
            PolicyVersion = model.PolicyVersion,
            ClusterId = top1,
            Confidence = confidence,
            ConfidenceFloor = effectiveFloor,
            Top1CosineSim = top1Sim,
            Top2CosineSim = top2Sim,
            Decision = decisionKind,
            Reason = reason,
            Alternatives = withDeltas,
            StrongestModel = strongest ?? chosen,
            EstCostUsd = chosenCost,
            EstCostDeltaVsBigUsd = chosenCost - strongestCost,
            SessionPinApplied = pinApplied,
            SessionPinReason = pinReason,
            PricingSnapshotDate = pricing.SnapshotDate,
            CapabilityNotice = capabilityNotice,
        };
    }

    private (ModelRef Chosen, RoutingDecisionKind Kind, RoutingReason Reason, bool PinApplied, SessionPinReason? PinReason) Select(
        ChatRequest request, RoutingContext context, List<Alternative> alternatives, double confidence, int clusterId,
        string? sessionKey, double effectiveFloor, ModelRef escalationTarget, IReadOnlySet<string>? allowed)
    {
        // 1. Reasoning continuity: a prior thinking signature forces its origin model (research.md R2).
        // This bypasses the allow-list on purpose: a thinking block must return to the model that
        // produced it, or the conversation breaks.
        var continuity = FindContinuityModel(request, context.CandidatePool);
        if (continuity is not null)
        {
            return (continuity, RoutingDecisionKind.Routed, RoutingReason.SessionPinned, true, SessionPinReason.WarmCache);
        }

        // 2. Session pin: keep the conversation warm on the same upstream while the cluster is
        // unchanged, unless an allow-list is in force and the pinned model is not on it.
        if (pinner is not null && sessionKey is not null)
        {
            var pinned = pinner.GetPin(sessionKey, clusterId);
            if (pinned is not null && context.CandidatePool.Contains(pinned) && IsAllowed(pinned, allowed))
            {
                return (pinned, RoutingDecisionKind.Routed, RoutingReason.SessionPinned, true, SessionPinReason.WarmCache);
            }
        }

        // 3. Confidence gate / capability exhaustion → escalate to the (allow-list-aware) strong target.
        if (confidence < effectiveFloor || alternatives.Count == 0)
        {
            var reason = alternatives.Count == 0 ? RoutingReason.LowConfidenceCluster : RoutingReason.ConfidenceBelowFloor;
            pinner?.Pin(sessionKey!, escalationTarget, clusterId);
            return (escalationTarget, RoutingDecisionKind.Escalated, reason, false, null);
        }

        // 4. Cheapest capable.
        var chosen = alternatives[0].Model;
        if (sessionKey is not null)
        {
            pinner?.Pin(sessionKey, chosen, clusterId);
        }

        return (chosen, RoutingDecisionKind.Routed, RoutingReason.CheapestCapable, false, null);
    }

    /// <summary>
    /// The model to escalate to under an allow-list. The configured strong default when it is allowed
    /// (or no allow-list is active); otherwise the strongest allowed cluster candidate, then the most
    /// capable allowed model reachable in the pool, then any allowed model in the pool even if it can't
    /// serve the request (the caller's capability guard refuses it, so the list still holds). Only when
    /// no allowed model is in the pool at all does this return the strong default, and the caller must
    /// refuse that decision rather than serve a model the list never named.
    /// </summary>
    private ModelRef ResolveEscalationTarget(
        ChatRequest request, RoutingContext context, IReadOnlySet<string>? allowed, bool allowlistActive,
        ModelRef? strongestAllowed, int estInputTokens, int estOutputTokens)
    {
        if (!allowlistActive || IsAllowed(context.StrongDefault, allowed))
        {
            return context.StrongDefault;
        }

        if (strongestAllowed is not null)
        {
            return strongestAllowed;
        }

        var allowedInPool = context.CandidatePool
            .Where(m => IsAllowed(m, allowed))
            .OrderByDescending(m => pricing.EstimateUsd(m, estInputTokens, estOutputTokens))
            .ToList();

        return allowedInPool.FirstOrDefault(m => guard?.Check(request, m) is not { Allowed: false })
            ?? allowedInPool.FirstOrDefault()
            ?? context.StrongDefault;
    }

    /// <summary>True when no allow-list is in force or the list names this model.</summary>
    public static bool IsAllowed(ModelRef model, IReadOnlySet<string>? allowed) =>
        allowed is null || allowed.Contains(ModelKey(model));

    private static string ModelKey(ModelRef model) =>
        $"{model.Provider.Value}/{model.ModelId}";

    /// <summary>Find the origin model of a prior thinking signature, if it is in the pool.</summary>
    private static ModelRef? FindContinuityModel(ChatRequest request, IReadOnlyList<ModelRef> pool)
    {
        foreach (var message in request.Messages)
        {
            foreach (var part in message.Parts)
            {
                if (part is ThinkingPart { Signature: not null, OriginProvider: { } provider, OriginModelId: { } modelId })
                {
                    var match = pool.FirstOrDefault(m => m.Provider == provider && m.ModelId == modelId);
                    if (match is not null)
                    {
                        return match;
                    }
                }
            }
        }

        return null;
    }

    private static string ExtractRoutingText(ChatRequest request)
    {
        var parts = new List<string>();
        foreach (var s in request.System)
        {
            parts.Add(s.Text);
        }

        foreach (var message in request.Messages)
        {
            if (message.Role is Role.User or Role.System)
            {
                foreach (var part in message.Parts)
                {
                    if (part is TextPart text)
                    {
                        parts.Add(text.Text);
                    }
                }
            }
        }

        return string.Join('\n', parts);
    }

    private (int Top1, double Top1Sim, double Top2Sim) NearestCentroids(float[] vector)
    {
        var best = -1;
        double bestSim = double.NegativeInfinity;
        double secondSim = double.NegativeInfinity;

        for (var c = 0; c < model.K; c++)
        {
            var sim = Dot(vector, model.Centroids[c]);
            if (sim > bestSim)
            {
                secondSim = bestSim;
                bestSim = sim;
                best = c;
            }
            else if (sim > secondSim)
            {
                secondSim = sim;
            }
        }

        if (double.IsNegativeInfinity(secondSim))
        {
            secondSim = bestSim;
        }

        return (best, bestSim, secondSim);
    }

    private double SoftmaxTop1Confidence(float[] vector, int top1)
    {
        double sumExp = 0;
        double topExp = 0;
        for (var c = 0; c < model.K; c++)
        {
            var distance = 1.0 - Dot(vector, model.Centroids[c]);
            var e = Math.Exp(-distance / options.Temperature);
            sumExp += e;
            if (c == top1)
            {
                topExp = e;
            }
        }

        return sumExp <= 0 ? 0 : topExp / sumExp;
    }

    private static double Dot(float[] a, float[] b)
    {
        double sum = 0;
        for (var i = 0; i < a.Length; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    private static int EstimateInputTokens(string text) => Math.Max(1, text.Length / 4);
}
