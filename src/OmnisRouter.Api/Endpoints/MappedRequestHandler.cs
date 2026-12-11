using System.Diagnostics;
using System.Runtime.CompilerServices;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Api.Routing;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;
using OmnisRouter.Routing.Mapping;
using OmnisRouter.Upstream.Providers;
using OmnisRouter.Vigil;

namespace OmnisRouter.Api.Endpoints;

/// <summary>
/// Serves an Anthropic-format request whose Claude family has a slot map: walk the chain, answer
/// from the first model that takes it, and log a "mapped" receipt. Cache hygiene doesn't run here:
/// its maths is Anthropic's cache pricing, which doesn't apply to these providers.
/// </summary>
internal static class MappedRequestHandler
{
    internal const string PolicyVersion = "slotmap-v1";
    private static readonly TimeSpan BuiltInFirstByteTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Ceiling on a whole non-streaming answer. Streams get their first-byte timeout from
    /// <see cref="StreamPrimer"/>; without this a stalled endpoint would hang until the client gave up.
    /// </summary>
    internal static readonly TimeSpan NonStreamingTimeout = TimeSpan.FromMinutes(5);

    public static async Task<IResult> ExecuteAsync(
        HttpContext http,
        IFormatAdapter adapter,
        ChatRequest request,
        string requestHash,
        RoutedRequestHandler.AttributionTags tags,
        IReadOnlyList<ModelRef> chain,
        SlotMapSnapshot snapshot,
        IReadOnlySet<string>? allowedModelKeys,
        IReadOnlyDictionary<ProviderId, IUpstreamClient> builtIns,
        IUpstreamClientFactory factory,
        IProviderCredentialResolver credentials,
        IImageMaterializer materializer,
        MappedChainWalker walker,
        IDecisionLog decisionLog,
        IPricingBook pricing,
        VigilPolicyState policyState,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var requestedModel = request.Model ?? string.Empty;

        // Models the walker has handed to an attempt, so a failure it doesn't catch (a disconnect, a
        // bad response body) can still be logged with how far the chain got.
        var tried = new List<ModelRef>();
        IReadOnlyList<ChainAttempt>? finalTrail = null;
        ModelRef? answered = null;
        var successLogged = false;

        void Admit(ModelRef model)
        {
            // The OmnisVigil allow-list holds here as it does for the scorer. A user-added provider is
            // allowed only when its provider/model key is listed: there is no wildcard.
            // Only null means unrestricted: an empty set (allow-lists that share nothing) allows nothing.
            if (allowedModelKeys is not null && !allowedModelKeys.Contains($"{model.Provider.Value}/{model.ModelId}"))
            {
                throw new CandidateUnavailableException("not allowed by policy");
            }

            tried.Add(model);
        }

        try
        {
            if (request.Stream)
            {
                var result = await walker.RunAsync(request, chain, async (model, token) =>
                {
                    Admit(model);
                    var prepared = await PrepareAsync(model, request, snapshot, builtIns, factory, credentials, materializer, token);
                    var events = prepared.Client.StreamAsync(prepared.Request, model, prepared.Credential, token);
                    return await StreamPrimer.PrimeAsync(events, prepared.FirstByteTimeout, token);
                }, cancellationToken);

                (finalTrail, answered) = (result.Trail, result.Answered);
                var decision = Decision(result.Answered, pricing);
                WriteHeaders(http.Response, decision, requestedModel, result.Trail);
                var logged = LogWhenDone(result.Value, entryFor: (usage, ct) => Entry(
                    request, decision, requestHash, usage, tags, pricing, snapshot, requestedModel, result.Trail, stopwatch, ct),
                    decisionLog, policyState, tags, cancellationToken);
                return TypedResults.ServerSentEvents(adapter.ToClientStream(logged, decision, cancellationToken));
            }

            var answer = await walker.RunAsync(request, chain, async (model, token) =>
            {
                Admit(model);
                var prepared = await PrepareAsync(model, request, snapshot, builtIns, factory, credentials, materializer, token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(NonStreamingTimeout);
                try
                {
                    return await prepared.Client.SendAsync(prepared.Request, model, prepared.Credential, timeout.Token);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new TimeoutException($"No response within {NonStreamingTimeout.TotalMinutes:0} minutes.");
                }
            }, cancellationToken);

            (finalTrail, answered) = (answer.Trail, answer.Answered);
            var chosen = Decision(answer.Answered, pricing);
            WriteHeaders(http.Response, chosen, requestedModel, answer.Trail);
            var entry = Entry(request, chosen, requestHash, answer.Value.Usage, tags, pricing, snapshot, requestedModel, answer.Trail, stopwatch, cancellationToken);
            policyState.RecordSpend(tags.Project, entry.ActualCostUsd ?? 0m);
            await decisionLog.AppendAsync(entry, cancellationToken);
            successLogged = true;
            var json = adapter.ToClientResponse(answer.Value, chosen);
            return Results.Content(json.GetRawText(), "application/json");
        }
        catch (NoMappedModelAvailableException ex)
        {
            var failed = Entry(request, Decision(chain[^1], pricing), requestHash, usage: null, tags, pricing, snapshot,
                requestedModel, ex.Trail, stopwatch, CancellationToken.None);
            await decisionLog.AppendAsync(failed, CancellationToken.None);
            throw new OmnisException(503, "no_mapped_model_available", ex.Message);
        }
        catch (Exception ex)
        {
            if (successLogged)
            {
                // The success row is already written (ToClientResponse failed after it): don't add a second.
                throw;
            }

            // Matches the scorer: a disconnect logs Cancelled, anything else UpstreamError, then rethrows.
            var cancelled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
            var trail = finalTrail ?? PartialTrail(tried, cancelled ? "cancelled" : "failed");
            var model = answered ?? (tried.Count > 0 ? tried[^1] : chain[^1]);
            var failed = Entry(request, Decision(model, pricing), requestHash, usage: null, tags, pricing, snapshot,
                requestedModel, trail, stopwatch, cancelled ? cancellationToken : CancellationToken.None);
            await decisionLog.AppendAsync(failed, CancellationToken.None);
            throw;
        }
    }

    /// <summary>The trail when the walker didn't finish: every model tried, the last one with the failure.</summary>
    private static List<ChainAttempt> PartialTrail(List<ModelRef> tried, string lastOutcome) =>
        tried.Select((m, i) => new ChainAttempt(m, i == tried.Count - 1 ? lastOutcome : "tried")).ToList();

    private sealed record Prepared(IUpstreamClient Client, ProviderCredential Credential, ChatRequest Request, TimeSpan FirstByteTimeout);

    private static async Task<Prepared> PrepareAsync(
        ModelRef model, ChatRequest request, SlotMapSnapshot snapshot,
        IReadOnlyDictionary<ProviderId, IUpstreamClient> builtIns, IUpstreamClientFactory factory,
        IProviderCredentialResolver credentials, IImageMaterializer materializer, CancellationToken ct)
    {
        IUpstreamClient client;
        TimeSpan timeout;
        bool needsKey;

        if (snapshot.Endpoints.TryGetValue(model.Provider, out var endpoint))
        {
            client = factory.Create(endpoint);
            timeout = endpoint.FirstByteTimeout;
            needsKey = endpoint.Auth != AuthHeaderStyle.None;
        }
        else if (builtIns.TryGetValue(model.Provider, out var builtIn))
        {
            client = builtIn;
            timeout = BuiltInFirstByteTimeout;
            needsKey = true;
        }
        else
        {
            throw new CandidateUnavailableException("provider not configured");
        }

        ProviderCredential credential;
        if (needsKey)
        {
            try
            {
                credential = await credentials.ResolveAsync(RoutedRequestHandler.DefaultTenant, model.Provider, ct);
            }
            catch (OmnisException ex) when (ex.Code == "no_provider_key")
            {
                throw new CandidateUnavailableException("no key");
            }
        }
        else
        {
            credential = new ProviderCredential(model.Provider, string.Empty);
        }

        var shaped = MappedRequestShaper.Shape(request, model);
        if (model.Provider != ProviderId.OpenAI)
        {
            shaped = await materializer.MaterializeAsync(shaped, ct);
        }

        return new Prepared(client, credential, shaped, timeout);
    }

    private static ModelDecision Decision(ModelRef answered, IPricingBook pricing) => new()
    {
        Chosen = answered,
        PolicyVersion = PolicyVersion,
        Confidence = 1,
        Decision = RoutingDecisionKind.Routed,
        Reason = RoutingReason.SlotMapped,
        PricingSnapshotDate = pricing.SnapshotDate,
    };

    private static void WriteHeaders(HttpResponse response, ModelDecision decision, string requestedModel, IReadOnlyList<ChainAttempt> trail)
    {
        RoutedRequestHandler.WriteReceiptHeaders(response, decision);
        // The requested model comes straight from the client's body, so it is cleaned before it can
        // break the response headers.
        response.Headers["X-Omnis-Requested-Model"] = HeaderText.Sanitise(Cap(requestedModel, 200));
        response.Headers["X-Omnis-Fallback"] = HeaderText.Sanitise(Cap(string.Join("; ", trail), 1000));
    }

    private static DecisionLogEntry Entry(
        ChatRequest request, ModelDecision decision, string requestHash, Usage? usage,
        RoutedRequestHandler.AttributionTags tags, IPricingBook pricing, SlotMapSnapshot snapshot,
        string requestedModel, IReadOnlyList<ChainAttempt> trail, Stopwatch stopwatch, CancellationToken ct)
    {
        var outcome = usage is not null ? RequestOutcome.Success
            : ct.IsCancellationRequested ? RequestOutcome.Cancelled
            : RequestOutcome.UpstreamError;

        // The scorer's actual-cost maths reads the pinned snapshot, which has no price for a
        // user-added model, so the usage is withheld here and the mapped prices are applied below.
        var entry = RoutedRequestHandler.BuildLogEntry(request, decision, requestHash, outcome, stopwatch.ElapsedMilliseconds, usage: null, tags, pricing);

        var cost = usage is null ? null : MappedPricing.CostUsd(decision.Chosen, usage, snapshot, pricing);
        var requested = usage is null ? null : MappedPricing.RequestedCostUsd(requestedModel, decision.Chosen, usage, snapshot, pricing);

        return entry with
        {
            Selection = "mapped",
            RequestedModel = Cap(requestedModel, 200),
            FallbackTrail = Cap(string.Join("; ", trail), 1000),
            ActualInputTokens = usage?.InputTokens,
            ActualOutputTokens = usage?.OutputTokens,
            ActualCacheCreationTokens = usage?.CacheCreationTokens,
            ActualCacheReadTokens = usage?.CacheReadTokens,
            EstCostUsd = 0m,
            EstCostDeltaVsBigUsd = 0m,
            ActualCostUsd = cost,
            ActualCostDeltaVsBigUsd = usage is null ? null : 0m,
            MappedSavingUsd = cost is { } c && requested is { } r ? r - c : null,
        };
    }

    private static async IAsyncEnumerable<NeutralStreamEvent> LogWhenDone(
        IAsyncEnumerable<NeutralStreamEvent> source,
        Func<Usage?, CancellationToken, DecisionLogEntry> entryFor,
        IDecisionLog decisionLog,
        VigilPolicyState policyState,
        RoutedRequestHandler.AttributionTags tags,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Usage? usage = null;
        try
        {
            await foreach (var e in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (e is StreamMessageStop stop)
                {
                    usage = stop.Usage;
                }

                yield return e;
            }
        }
        finally
        {
            var entry = entryFor(usage, cancellationToken);
            policyState.RecordSpend(tags.Project, entry.ActualCostUsd ?? 0m);
            await decisionLog.AppendAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static string Cap(string value, int max) => value.Length > max ? value[..max] : value;
}
