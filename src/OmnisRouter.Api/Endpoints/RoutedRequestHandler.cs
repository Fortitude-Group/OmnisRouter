using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Api.Routing;
using OmnisRouter.CacheHygiene;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;
using OmnisRouter.Routing;
using OmnisRouter.Routing.Mapping;
using OmnisRouter.Upstream.Providers;
using OmnisRouter.Vigil;

namespace OmnisRouter.Api.Endpoints;

/// <summary>
/// The shared routed-request pipeline behind all three ingress formats: normalize → route →
/// capability-guard → BYOK → (materialize remote images for providers that can't deref) → dispatch
/// → translate back to the client's format → receipt headers → content-free decision-log entry.
/// </summary>
internal static class RoutedRequestHandler
{
    internal const string DefaultTenant = "default";

    public static async Task<IResult> ExecuteAsync(
        HttpContext http,
        ClientFormat format,
        string? pathModel,
        bool? forceStream,
        IEnumerable<IFormatAdapter> adapters,
        IEnumerable<IUpstreamClient> upstreams,
        IRoutingPolicy policy,
        RoutingDefaults defaults,
        IProviderCredentialResolver credentials,
        IDecisionLog decisionLog,
        ICapabilityGuard guard,
        IImageMaterializer materializer,
        IPricingBook pricing,
        VigilPolicyState policyState,
        CacheHygieneService cacheHygiene,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var adapter = adapters.FirstOrDefault(a => a.Format == format)
            ?? throw new OmnisException(500, "adapter_unavailable", $"{format} adapter is not registered.");

        JsonElement body;
        try
        {
            body = await http.Request.ReadFromJsonAsync<JsonElement>(cancellationToken);
        }
        catch (JsonException)
        {
            throw new OmnisException(400, "invalid_request", "Request body is not valid JSON.");
        }

        var request = WithClientSessionId(adapter.ToInternal(body, pathModel), http.Request);
        if (forceStream is { } stream)
        {
            request = request with { Stream = stream };
        }

        var requestHash = HashRequest(body);
        var tags = ReadTags(http.Request);

        // OmnisVigil governance gate: an engaged org kill-switch or an exhausted budget cap halts the
        // request before any spend. It runs before routing, so a capped or killed scope is refused even
        // when nothing is routable. A no-op when the integration is off, since with no policy every
        // request is allowed.
        switch (policyState.Evaluate(tags.Project, tags.Team))
        {
            case PolicyGate.OrgKilled:
                throw new OmnisException(403, "org_kill_switch", "OmnisVigil org kill-switch is engaged; routing is halted.");
            case PolicyGate.TeamKilled:
                throw new OmnisException(403, "team_kill_switch", "OmnisVigil kill-switch is engaged for this team; routing is halted.");
            case PolicyGate.OverBudget:
                throw new OmnisException(402, "budget_cap_exceeded", "The OmnisVigil budget cap for this scope has been reached.");
        }

        // A Claude family with a slot map goes down the user's chain, not through the scorer.
        if (format == ClientFormat.Anthropic
            && SlotParser.TryParse(request.Model, out var slot)
            && http.RequestServices.GetService<SlotMapStore>() is { } slotMaps
            && slotMaps.Current is var snapshot
            && snapshot.Chains.TryGetValue(slot, out var chain)
            && chain.Count > 0)
        {
            var services = http.RequestServices;
            return await MappedRequestHandler.ExecuteAsync(
                http, adapter, request, requestHash, tags, chain, snapshot,
                BuildRoutingOverride(policyState.Current, tags.Project)?.AllowedModelKeys,
                upstreams.GroupBy(u => u.Provider).ToDictionary(g => g.Key, g => g.First()),
                services.GetRequiredService<IUpstreamClientFactory>(),
                credentials, materializer,
                services.GetRequiredService<MappedChainWalker>(),
                decisionLog, pricing, policyState, stopwatch, cancellationToken);
        }

        // Allow-lists that are both set but share no model leave nothing allowed. Refuse rather than let
        // the scorer route a request no model may serve.
        var routingOverride = BuildRoutingOverride(policyState.Current, tags.Project);
        if (routingOverride?.AllowedModelKeys is { Count: 0 })
        {
            throw new OmnisException(503, "no_routable_models",
                "The OmnisVigil allow-lists for this request share no model, so nothing is allowed.");
        }

        var keyedProviders = await credentials.ConfiguredProvidersAsync(DefaultTenant, cancellationToken);
        var routingContext = RoutingPipeline.BuildContext(upstreams, defaults, DefaultTenant, keyedProviders, out var upstreamByProvider);
        var decision = policy.Decide(request, routingContext, routingOverride);

        // An allow-list always holds: if no model it names is reachable, refuse rather than serve one
        // it doesn't. The one exception is reasoning continuity, which returns a signed thinking block
        // to the model that produced it (the session pin itself never picks a model off the list).
        if (!ClusterScorerPolicy.IsAllowed(decision.Chosen, routingOverride?.AllowedModelKeys)
            && decision.Reason != RoutingReason.SessionPinned)
        {
            throw new OmnisException(503, "no_routable_models",
                "None of the models the OmnisVigil allow-list names is reachable (check that a key is set for them).");
        }

        // A thinking block another provider signed (an earlier mapped turn) can't be replayed here.
        request = MappedRequestShaper.StripForeignThinking(request, decision.Chosen.Provider);

        // Final guardrail: refuse (don't silently degrade) if even the chosen model can't serve the
        // request — e.g. a vision request when no reachable model has vision (research.md R2).
        if (guard.Check(request, decision.Chosen) is { Allowed: false, Code: { } code, Message: { } message })
        {
            throw new OmnisException(400, code, message);
        }

        WriteReceiptHeaders(http.Response, decision);

        var upstream = upstreamByProvider[decision.Chosen.Provider];
        var credential = await credentials.ResolveAsync(DefaultTenant, decision.Chosen.Provider, cancellationToken);

        // Providers other than OpenAI can't dereference a remote image URL — fetch+inline first.
        var materialized = decision.Chosen.Provider == ProviderId.OpenAI
            ? request
            : await materializer.MaterializeAsync(request, cancellationToken);

        // Apply any enabled, provably-safe cache-hygiene fix to the request before it is forwarded, so
        // the miss becomes a read. Off by default; fail-open (a fix never breaks dispatch).
        var (toDispatch, appliedFixes) = cacheHygiene.Normalise(materialized);

        if (request.Stream)
        {
            var events = upstream.StreamAsync(toDispatch, decision.Chosen, credential, cancellationToken);
            // Actual usage only lands on the terminal stream event, so the log entry is appended
            // when the stream completes, not before. CaptureAndLog passes events through untouched
            // and records the real token accounting on the way past.
            var logged = CaptureAndLog(
                events, decisionLog, request, materialized, toDispatch, appliedFixes, decision, requestHash, tags, pricing, policyState, cacheHygiene, stopwatch, cancellationToken);
            return TypedResults.ServerSentEvents(adapter.ToClientStream(logged, decision, cancellationToken));
        }

        try
        {
            var response = await upstream.SendAsync(toDispatch, decision.Chosen, credential, cancellationToken);

            // Measure cache hygiene from the real usage, off the request's critical work and fail-open.
            // On the non-streaming path the result is known before the body is written, so it rides the
            // receipt headers. (Streaming sends headers first; there it flows to the log only.)
            var cacheResult = cacheHygiene.Analyse(materialized, toDispatch, appliedFixes, decision.Chosen, response.Usage);
            if (cacheResult is not null)
            {
                WriteCacheHeaders(http.Response, cacheResult);
            }

            var entry = BuildLogEntry(request, decision, requestHash, RequestOutcome.Success, stopwatch.ElapsedMilliseconds, response.Usage, tags, pricing, cacheResult);
            policyState.RecordSpend(tags.Project, entry.ActualCostUsd ?? 0m);
            await decisionLog.AppendAsync(entry, cancellationToken);
            var json = adapter.ToClientResponse(response, decision);
            return Results.Content(json.GetRawText(), "application/json");
        }
        catch (OperationCanceledException)
        {
            await decisionLog.AppendAsync(
                BuildLogEntry(request, decision, requestHash, RequestOutcome.Cancelled, stopwatch.ElapsedMilliseconds, usage: null, tags, pricing),
                CancellationToken.None);
            throw;
        }
        catch
        {
            await decisionLog.AppendAsync(
                BuildLogEntry(request, decision, requestHash, RequestOutcome.UpstreamError, stopwatch.ElapsedMilliseconds, usage: null, tags, pricing),
                CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// Passes a neutral event stream through to the client while capturing the terminal usage, then
    /// appends the content-free decision-log entry once the stream ends. The append runs from the
    /// iterator's finally, so it fires whether the stream completes, errors, or the client
    /// disconnects (fail-open: routing is never blocked by logging).
    /// </summary>
    private static async IAsyncEnumerable<NeutralStreamEvent> CaptureAndLog(
        IAsyncEnumerable<NeutralStreamEvent> source,
        IDecisionLog decisionLog,
        ChatRequest request,
        ChatRequest materialized,
        ChatRequest toDispatch,
        IReadOnlySet<FixClass> appliedFixes,
        ModelDecision decision,
        string requestHash,
        AttributionTags tags,
        IPricingBook pricing,
        VigilPolicyState policyState,
        CacheHygieneService cacheHygiene,
        Stopwatch stopwatch,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Usage? usage = null;
        try
        {
            await foreach (var ev in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (ev is StreamMessageStop stop)
                {
                    usage = stop.Usage;
                }

                yield return ev;
            }
        }
        finally
        {
            var outcome = usage is not null
                ? RequestOutcome.Success
                : cancellationToken.IsCancellationRequested
                    ? RequestOutcome.Cancelled
                    : RequestOutcome.UpstreamError;

            // Off the client's hot path (the stream has ended): measure cache hygiene, which keeps the
            // lineage warm for streaming traffic. The headers are long gone, so the result lands in the
            // log/ingest (US4). Fail-open inside the service.
            var cacheResult = usage is not null
                ? cacheHygiene.Analyse(materialized, toDispatch, appliedFixes, decision.Chosen, usage)
                : null;

            var entry = BuildLogEntry(request, decision, requestHash, outcome, stopwatch.ElapsedMilliseconds, usage, tags, pricing, cacheResult);
            policyState.RecordSpend(tags.Project, entry.ActualCostUsd ?? 0m);
            await decisionLog.AppendAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static DecisionLogEntry BuildLogEntry(
        ChatRequest request, ModelDecision d, string requestHash, RequestOutcome outcome, long latencyMs,
        Usage? usage, AttributionTags tags, IPricingBook pricing, CacheHygieneResult? cache = null)
    {
        decimal? actualCostUsd = null;
        decimal? actualCostDeltaVsBigUsd = null;
        if (usage is not null)
        {
            // Defensive: a missing price for the chosen or strongest model must never break request
            // logging, so the actual-cost figures fall back to null rather than throw.
            try
            {
                var chosenCost = pricing.EstimateUsd(d.Chosen, usage);
                var strongestCost = pricing.EstimateUsd(d.StrongestModel ?? d.Chosen, usage);
                actualCostUsd = chosenCost;
                actualCostDeltaVsBigUsd = chosenCost - strongestCost;
            }
            catch (KeyNotFoundException)
            {
                actualCostUsd = null;
                actualCostDeltaVsBigUsd = null;
            }
        }

        return new()
        {
            TenantId = DefaultTenant,
            Timestamp = DateTimeOffset.UtcNow,
            SessionId = request.SessionId,
            RequestHash = requestHash,
            ClientFormat = request.OriginFormat,
            ClusterId = d.ClusterId,
            ChosenProvider = d.Chosen.Provider,
            ChosenModelId = d.Chosen.ModelId,
            Confidence = d.Confidence,
            Top1Sim = d.Top1CosineSim,
            Top2Sim = d.Top2CosineSim,
            Margin = d.Margin,
            Decision = d.Decision,
            Reason = d.Reason,
            PolicyVersion = d.PolicyVersion,
            EstCostUsd = d.EstCostUsd,
            EstCostDeltaVsBigUsd = d.EstCostDeltaVsBigUsd,
            SessionPinApplied = d.SessionPinApplied,
            Outcome = outcome,
            Selection = "scored",
            LatencyMs = (int)Math.Min(latencyMs, int.MaxValue),
            ActualInputTokens = usage?.InputTokens,
            ActualOutputTokens = usage?.OutputTokens,
            ActualCacheCreationTokens = usage?.CacheCreationTokens,
            ActualCacheReadTokens = usage?.CacheReadTokens,
            ActualCostUsd = actualCostUsd,
            ActualCostDeltaVsBigUsd = actualCostDeltaVsBigUsd,
            TagProject = tags.Project,
            TagTeam = tags.Team,
            TagClientName = tags.ClientName,
            TagCommit = tags.Commit,
            TagBranch = tags.Branch,
            CacheCause = cache?.Cause?.Wire(),
            CacheAvoidable = cache?.Avoidable,
            CacheRecomputedTokens = cache?.RecomputedTokens,
            CacheWasteGbp = cache?.WasteGbp,
            CacheFixApplied = cache?.FixApplied?.Wire(),
            CacheSavedTokens = cache?.SavedTokens,
            CacheSavedGbp = cache?.SavedGbp,
            CachePricingVersion = cache?.Pricing?.PricingVersion,
            CacheFxDate = cache?.Pricing?.FxDate,
            CacheUsdGbp = cache?.Pricing?.UsdGbp,
            CacheShadowPrice = cache?.Pricing?.ShadowPrice,
        };
    }

    /// <summary>Caller-supplied attribution labels, content-free, each length-capped by the router.</summary>
    internal readonly record struct AttributionTags(
        string? Project, string? Team, string? ClientName, string? Commit, string? Branch);

    /// <summary>
    /// Surfaces the client's <c>X-Omnis-Session-Id</c> on <see cref="ChatRequest.SessionId"/>, so the
    /// session pin, cache-hygiene lineage and decision log key on it in preference to the derived
    /// hash (research.md R4). Absent header leaves the request untouched.
    /// </summary>
    internal static ChatRequest WithClientSessionId(ChatRequest request, HttpRequest http) =>
        Cap(http, "X-Omnis-Session-Id") is { } sessionId ? request with { SessionId = sessionId } : request;

    private static string? Cap(HttpRequest r, string header)
    {
        var v = r.Headers[header].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(v))
        {
            return null;
        }

        return v.Length > 200 ? v[..200] : v;
    }

    private static AttributionTags ReadTags(HttpRequest req)
    {
        return new AttributionTags(
            Cap(req, "X-Omnis-Project"),
            Cap(req, "X-Omnis-Team"),
            Cap(req, "X-Omnis-Client"),
            Cap(req, "X-Omnis-Commit"),
            Cap(req, "X-Omnis-Branch"));
    }

    /// <summary>Translate the current OmnisVigil policy into a routing override, or null when there is none.</summary>
    private static RoutingOverride? BuildRoutingOverride(VigilPolicy? policy, string? project)
    {
        if (policy is null)
        {
            return null;
        }

        // Null means no list is in force. An empty set means lists were set and nothing is allowed.
        IReadOnlyList<string>? allowed = policy.AllowedModels.Count > 0 ? policy.AllowedModels : null;

        // A tagged request gets the most-restrictive of the tenant-wide list and the project's own
        // list (their intersection, which can be empty); if only one of the two is set, that one applies.
        if (!string.IsNullOrEmpty(project)
            && policy.AllowedModelsByProject.TryGetValue(project, out var perProject) && perProject.Count > 0)
        {
            allowed = allowed is not null
                ? allowed.Intersect(perProject, StringComparer.OrdinalIgnoreCase).ToList()
                : perProject;
        }

        return new RoutingOverride
        {
            ConfidenceFloor = policy.ConfidenceFloor,
            AllowedModelKeys = allowed is null
                ? null
                : new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase),
        };
    }

    private static string HashRequest(JsonElement body) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body.GetRawText())));

    internal static void WriteReceiptHeaders(HttpResponse response, ModelDecision d)
    {
        var h = response.Headers;
        h["X-Omnis-Model"] = d.Chosen.ToString();
        h["X-Omnis-Selection"] = d.Reason == RoutingReason.SlotMapped ? "mapped" : "scored";
        h["X-Omnis-Confidence"] = d.Confidence.ToString("0.####", CultureInfo.InvariantCulture);
        h["X-Omnis-Cluster"] = d.ClusterId.ToString(CultureInfo.InvariantCulture);
        h["X-Omnis-Policy"] = d.PolicyVersion;
        h["X-Omnis-Decision"] = d.Decision.ToString();
        h["X-Omnis-Reason"] = d.Reason.ToString();
        h["X-Omnis-Cost-Usd"] = d.EstCostUsd.ToString("0.######", CultureInfo.InvariantCulture);
        h["X-Omnis-Cost-Delta-Vs-Big"] = d.EstCostDeltaVsBigUsd.ToString("0.######", CultureInfo.InvariantCulture);
        h["X-Omnis-Session-Pin"] = d.SessionPinApplied ? "applied" : "none";
        if (!string.IsNullOrEmpty(d.CapabilityNotice))
        {
            h["X-Omnis-Capability-Notice"] = d.CapabilityNotice;
        }
    }

    /// <summary>Cache-hygiene receipt headers (contracts/receipt-cache-block.md). Content-free: labels and numbers.</summary>
    internal static void WriteCacheHeaders(HttpResponse response, CacheHygieneResult c)
    {
        var h = response.Headers;
        if (c.Cause is { } cause)
        {
            h["X-Omnis-Cache-Cause"] = cause.Wire();
        }

        h["X-Omnis-Cache-Avoidable"] = c.Avoidable ? "true" : "false";
        h["X-Omnis-Cache-Recomputed-Tokens"] = c.RecomputedTokens.ToString(CultureInfo.InvariantCulture);
        h["X-Omnis-Cache-Waste-Gbp"] = c.WasteGbp.ToString("0.######", CultureInfo.InvariantCulture);

        if (c.FixApplied is { } fix)
        {
            h["X-Omnis-Cache-Fix"] = fix.Wire();
            h["X-Omnis-Cache-Saved-Tokens"] = c.SavedTokens.ToString(CultureInfo.InvariantCulture);
            h["X-Omnis-Cache-Saved-Gbp"] = c.SavedGbp.ToString("0.######", CultureInfo.InvariantCulture);
        }

        if (c.Pricing is { } p)
        {
            h["X-Omnis-Cache-Pricing-Version"] = p.PricingVersion;
            h["X-Omnis-Cache-Fx-Date"] = p.FxDate;
            h["X-Omnis-Cache-Shadow"] = p.ShadowPrice ? "true" : "false";
        }
    }
}
