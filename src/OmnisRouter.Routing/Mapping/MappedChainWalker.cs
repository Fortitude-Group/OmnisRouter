using System.Globalization;
using System.Net;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

public sealed record ChainAttempt(ModelRef Model, string Outcome)
{
    public override string ToString() => $"{Model}: {Outcome}";
}

public sealed record ChainResult<T>(ModelRef Answered, T Value, IReadOnlyList<ChainAttempt> Trail);

/// <summary>A candidate that can't be tried at all (no key, provider removed).</summary>
public sealed class CandidateUnavailableException(string reason) : Exception(reason);

public sealed class NoMappedModelAvailableException(IReadOnlyList<ChainAttempt> trail)
    : Exception("No mapped model could take the request. " + string.Join("; ", trail))
{
    public IReadOnlyList<ChainAttempt> Trail { get; } = trail;
}

/// <summary>
/// Walks a slot's fallback chain: guard, bench, call. A failure before the attempt returns (for a
/// stream, before its first event) moves on to the next model. A 429 benches the model for its
/// Retry-After, or 30 seconds without one.
/// </summary>
public sealed class MappedChainWalker(ICapabilityGuard guard, ProviderBench bench)
{
    public static readonly TimeSpan DefaultRateLimitBench = TimeSpan.FromSeconds(30);

    public async Task<ChainResult<T>> RunAsync<T>(
        ChatRequest request,
        IReadOnlyList<ModelRef> chain,
        Func<ModelRef, CancellationToken, Task<T>> attempt,
        CancellationToken cancellationToken)
    {
        var trail = new List<ChainAttempt>();
        foreach (var model in chain)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (guard.Check(request, model) is { Allowed: false, Code: var code })
            {
                trail.Add(new ChainAttempt(model, $"skipped: {code}"));
                continue;
            }

            if (bench.IsBenched(model, out var left))
            {
                trail.Add(new ChainAttempt(model, $"skipped: benched {Seconds(left)}s"));
                continue;
            }

            try
            {
                var value = await attempt(model, cancellationToken).ConfigureAwait(false);
                trail.Add(new ChainAttempt(model, "answered"));
                return new ChainResult<T>(model, value, trail);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (UpstreamHttpException ex) when (ex.Status == HttpStatusCode.TooManyRequests)
            {
                var wait = ex.RetryAfter is { } ra && ra > TimeSpan.Zero ? ra : DefaultRateLimitBench;
                bench.Bench(model, wait);
                trail.Add(new ChainAttempt(model, $"skipped: 429, benched {Seconds(wait)}s"));
            }
            catch (UpstreamHttpException ex)
            {
                trail.Add(new ChainAttempt(model, $"skipped: {(int)ex.Status}"));
            }
            catch (TimeoutException)
            {
                trail.Add(new ChainAttempt(model, "skipped: no response in time"));
            }
            catch (OperationCanceledException)
            {
                trail.Add(new ChainAttempt(model, "skipped: timed out"));
            }
            catch (CandidateUnavailableException ex)
            {
                trail.Add(new ChainAttempt(model, $"skipped: {ex.Message}"));
            }
            catch (HttpRequestException)
            {
                trail.Add(new ChainAttempt(model, "skipped: connection failed"));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new NoMappedModelAvailableException(trail);
    }

    private static string Seconds(TimeSpan t) =>
        Math.Ceiling(t.TotalSeconds).ToString(CultureInfo.InvariantCulture);
}
