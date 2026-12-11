using System.Net;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Routing.Tests.Mapping;

public class MappedChainWalkerTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly ModelRef A = new(ProviderId.Parse("groq"), "a") { Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools };
    private static readonly ModelRef B = new(ProviderId.Parse("nim"), "b") { Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools };
    private static readonly ModelRef Vision = new(ProviderId.Parse("nim"), "v") { Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools | ModelCapabilities.Vision };

    private static ChatRequest Request(RequestCapabilities caps = RequestCapabilities.None) => new()
    {
        Messages = [new Message(Role.User, [new TextPart("x")])],
        CapabilitiesUsed = caps,
        OriginFormat = ClientFormat.Anthropic,
    };

    private static (MappedChainWalker Walker, ProviderBench Bench, ManualTime Time) Make()
    {
        var time = new ManualTime();
        var bench = new ProviderBench(time);
        return (new MappedChainWalker(new MappedCapabilityGuard(), bench), bench, time);
    }

    [Fact]
    public async Task First_working_model_answers()
    {
        var (walker, _, _) = Make();
        var result = await walker.RunAsync(Request(), [A, B], (m, _) => Task.FromResult(m.ModelId), default);
        Assert.Equal(A, result.Answered);
        Assert.Equal("a", result.Value);
        Assert.Equal("groq/a: answered", Assert.Single(result.Trail).ToString());
    }

    [Fact]
    public async Task Rate_limit_benches_for_retry_after_and_falls_back()
    {
        var (walker, bench, time) = Make();
        var result = await walker.RunAsync(Request(), [A, B], (m, _) =>
            m == A ? throw new UpstreamHttpException(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(41)) : Task.FromResult("ok"), default);

        Assert.Equal(B, result.Answered);
        Assert.Equal("groq/a: skipped: 429, benched 41s", result.Trail[0].ToString());
        Assert.True(bench.IsBenched(A, out _));

        var calls = new List<ModelRef>();
        await walker.RunAsync(Request(), [A, B], (m, _) => { calls.Add(m); return Task.FromResult("ok"); }, default);
        Assert.Equal([B], calls);

        time.Now += TimeSpan.FromSeconds(42);
        Assert.False(bench.IsBenched(A, out _));
    }

    [Fact]
    public async Task Rate_limit_without_retry_after_benches_thirty_seconds()
    {
        var (walker, bench, time) = Make();
        await walker.RunAsync(Request(), [A, B], (m, _) =>
            m == A ? throw new UpstreamHttpException(HttpStatusCode.TooManyRequests, null) : Task.FromResult("ok"), default);
        time.Now += TimeSpan.FromSeconds(29);
        Assert.True(bench.IsBenched(A, out _));
        time.Now += TimeSpan.FromSeconds(2);
        Assert.False(bench.IsBenched(A, out _));
    }

    [Theory]
    [InlineData("5xx")]
    [InlineData("refused")]
    [InlineData("timeout")]
    [InlineData("nokey")]
    public async Task Other_failures_fall_back_without_benching(string kind)
    {
        var (walker, bench, _) = Make();
        Exception failure = kind switch
        {
            "5xx" => new UpstreamHttpException(HttpStatusCode.BadGateway, null),
            "refused" => new HttpRequestException("connection refused"),
            "timeout" => new TimeoutException(),
            _ => new CandidateUnavailableException("no key"),
        };

        var result = await walker.RunAsync(Request(), [A, B], (m, _) => m == A ? throw failure : Task.FromResult("ok"), default);

        Assert.Equal(B, result.Answered);
        Assert.StartsWith("groq/a: skipped: ", result.Trail[0].ToString());
        Assert.False(bench.IsBenched(A, out _));
    }

    [Fact]
    public async Task Vision_request_skips_models_without_vision()
    {
        var (walker, _, _) = Make();
        var result = await walker.RunAsync(Request(RequestCapabilities.Vision), [A, Vision], (m, _) => Task.FromResult("ok"), default);
        Assert.Equal(Vision, result.Answered);
        Assert.Equal("groq/a: skipped: vision_unsupported", result.Trail[0].ToString());
    }

    [Fact]
    public async Task Thinking_requests_are_not_refused_by_the_mapped_guard()
    {
        var (walker, _, _) = Make();
        var result = await walker.RunAsync(
            Request(RequestCapabilities.Thinking | RequestCapabilities.ThinkingWithSignature | RequestCapabilities.CachePinGuaranteed),
            [A], (m, _) => Task.FromResult("ok"), default);
        Assert.Equal(A, result.Answered);
    }

    [Fact]
    public async Task All_failing_throws_with_the_whole_trail()
    {
        var (walker, _, _) = Make();
        var ex = await Assert.ThrowsAsync<NoMappedModelAvailableException>(() =>
            walker.RunAsync<string>(Request(), [A, B], (_, _) => throw new UpstreamHttpException(HttpStatusCode.InternalServerError, null), default));
        Assert.Equal(2, ex.Trail.Count);
        Assert.Contains("groq/a: skipped: 500", ex.Message);
        Assert.Contains("nim/b: skipped: 500", ex.Message);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        var (walker, _, _) = Make();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            walker.RunAsync<string>(Request(), [A, B], (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.FromResult("x"); }, cts.Token));
    }

    [Fact]
    public async Task Cancellation_during_the_last_attempt_is_not_reported_as_exhaustion()
    {
        var (walker, _, _) = Make();
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            walker.RunAsync<string>(Request(), [A], async (_, _) =>
            {
                await cts.CancelAsync();
                throw new HttpRequestException("dropped");
            }, cts.Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task Non_positive_retry_after_benches_the_default(int seconds)
    {
        var (walker, bench, _) = Make();
        await walker.RunAsync(Request(), [A, B], (m, _) =>
            m == A ? throw new UpstreamHttpException(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(seconds)) : Task.FromResult("ok"), default);
        Assert.True(bench.IsBenched(A, out _));
    }

    [Fact]
    public void A_shorter_bench_never_shortens_an_existing_one()
    {
        var time = new ManualTime();
        var bench = new ProviderBench(time);
        bench.Bench(A, TimeSpan.FromSeconds(41));
        bench.Bench(A, TimeSpan.FromSeconds(5));
        time.Now += TimeSpan.FromSeconds(10);
        Assert.True(bench.IsBenched(A, out _));
    }
}
