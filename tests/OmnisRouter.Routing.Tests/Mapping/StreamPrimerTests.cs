using System.Runtime.CompilerServices;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Routing.Tests.Mapping;

public class StreamPrimerTests
{
    private static async IAsyncEnumerable<int> Source(TimeSpan firstDelay, bool failFirst, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Delay(firstDelay, ct);
        if (failFirst)
        {
            throw new HttpRequestException("boom");
        }

        yield return 1;
        await Task.Delay(50, ct);
        yield return 2;
    }

    [Fact]
    public async Task Replays_the_first_item_then_the_rest()
    {
        var primed = await StreamPrimer.PrimeAsync(Source(TimeSpan.Zero, false), TimeSpan.FromSeconds(5), default);
        var items = new List<int>();
        await foreach (var i in primed)
        {
            items.Add(i);
        }

        Assert.Equal([1, 2], items);
    }

    [Fact]
    public async Task Slow_first_item_is_a_timeout()
    {
        await Assert.ThrowsAsync<TimeoutException>(() =>
            StreamPrimer.PrimeAsync(Source(TimeSpan.FromSeconds(5), false), TimeSpan.FromMilliseconds(100), default));
    }

    [Fact]
    public async Task First_item_failure_surfaces_before_returning()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            StreamPrimer.PrimeAsync(Source(TimeSpan.Zero, true), TimeSpan.FromSeconds(5), default));
    }

    [Fact]
    public async Task Timer_is_disarmed_after_the_first_item()
    {
        var primed = await StreamPrimer.PrimeAsync(Source(TimeSpan.Zero, false), TimeSpan.FromMilliseconds(20), default);
        await Task.Delay(100);
        var items = new List<int>();
        await foreach (var i in primed)
        {
            items.Add(i);
        }

        Assert.Equal([1, 2], items);
    }

    private static async IAsyncEnumerable<int> DeafSource(TimeSpan delay)
    {
        await Task.Delay(delay);
        yield return 1;
    }

    private sealed class ThrowingSource : IAsyncEnumerable<int>
    {
        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("no enumerator");
    }

    [Fact]
    public async Task First_item_arriving_after_the_timer_fired_is_still_a_timeout()
    {
        await Assert.ThrowsAsync<TimeoutException>(() =>
            StreamPrimer.PrimeAsync(DeafSource(TimeSpan.FromMilliseconds(400)), TimeSpan.FromMilliseconds(50), default));
    }

    [Fact]
    public async Task Enumerator_creation_failure_is_rethrown()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StreamPrimer.PrimeAsync(new ThrowingSource(), TimeSpan.FromSeconds(5), default));
    }
}
