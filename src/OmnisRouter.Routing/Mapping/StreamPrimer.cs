using System.Runtime.CompilerServices;

namespace OmnisRouter.Routing.Mapping;

/// <summary>
/// Pulls the first item of a stream (for an upstream client that means the HTTP status is known) under
/// a timeout, so a failure can still fall back to the next model before anything reaches the client.
/// Returns a stream that replays that item and then continues.
/// </summary>
public static class StreamPrimer
{
    public static async Task<IAsyncEnumerable<T>> PrimeAsync<T>(
        IAsyncEnumerable<T> source, TimeSpan firstByteTimeout, CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        IAsyncEnumerator<T> enumerator;
        try
        {
            enumerator = source.GetAsyncEnumerator(cts.Token);
        }
        catch
        {
            cts.Dispose();
            throw;
        }

        cts.CancelAfter(firstByteTimeout);

        bool hasFirst;
        try
        {
            hasFirst = await enumerator.MoveNextAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            cts.Dispose();
            throw new TimeoutException($"No response within {firstByteTimeout.TotalSeconds:0}s.");
        }
        catch
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            cts.Dispose();
            throw;
        }

        cts.CancelAfter(Timeout.InfiniteTimeSpan);
        if (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The timer fired before it was disarmed, so the timeout stands.
            await enumerator.DisposeAsync().ConfigureAwait(false);
            cts.Dispose();
            throw new TimeoutException($"No response within {firstByteTimeout.TotalSeconds:0}s.");
        }

        return Replay(enumerator, hasFirst, cts);
    }

    private static async IAsyncEnumerable<T> Replay<T>(
        IAsyncEnumerator<T> enumerator, bool hasFirst, CancellationTokenSource cts,
        [EnumeratorCancellation] CancellationToken unused = default)
    {
        try
        {
            if (!hasFirst)
            {
                yield break;
            }

            yield return enumerator.Current;
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                yield return enumerator.Current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            cts.Dispose();
        }
    }
}
