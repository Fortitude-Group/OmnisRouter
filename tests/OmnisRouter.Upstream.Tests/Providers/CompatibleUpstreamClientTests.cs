using System.Net;
using System.Text;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Upstream.Providers;

namespace OmnisRouter.Upstream.Tests.Providers;

public class CompatibleUpstreamClientTests
{
    private sealed class Capture(HttpStatusCode status, string body, TimeSpan? retryAfter = null) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (retryAfter is { } ra)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(ra);
            }

            return Task.FromResult(response);
        }
    }

    private const string OpenAiOk =
        """{"id":"x","object":"chat.completion","created":0,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}""";

    private const string AnthropicOk =
        """{"id":"msg","type":"message","role":"assistant","model":"m","content":[{"type":"text","text":"hi"}],"stop_reason":"end_turn","usage":{"input_tokens":3,"output_tokens":1}}""";

    private static ChatRequest Ping() => new()
    {
        Messages = [new Message(Role.User, [new TextPart("ping")])],
        MaxTokens = 1,
        OriginFormat = ClientFormat.Anthropic,
    };

    private static ProviderEndpoint Endpoint(ProviderKind kind, string baseUrl, AuthHeaderStyle auth) =>
        new(ProviderId.Parse("test"), kind, baseUrl, auth);

    [Fact]
    public async Task OpenAi_compatible_posts_to_chat_completions_with_bearer()
    {
        var handler = new Capture(HttpStatusCode.OK, OpenAiOk);
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://api.groq.com/openai/v1/", AuthHeaderStyle.Bearer);
        var client = new OpenAiCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        var response = await client.SendAsync(Ping(), new ModelRef(endpoint.Id, "llama"), new ProviderCredential(endpoint.Id, "k1"), default);

        Assert.Equal("https://api.groq.com/openai/v1/chat/completions", handler.Last!.RequestUri!.ToString());
        Assert.Equal("Bearer k1", handler.Last.Headers.Authorization!.ToString());
        Assert.Equal(endpoint.Id, client.Provider);
        Assert.NotEmpty(response.Content);
    }

    [Fact]
    public async Task Local_endpoint_sends_no_auth_header()
    {
        var handler = new Capture(HttpStatusCode.OK, OpenAiOk);
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "http://127.0.0.1:11434/v1/", AuthHeaderStyle.None);
        var client = new OpenAiCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        await client.SendAsync(Ping(), new ModelRef(endpoint.Id, "qwen3"), new ProviderCredential(endpoint.Id, ""), default);

        Assert.Null(handler.Last!.Headers.Authorization);
    }

    [Fact]
    public async Task Anthropic_compatible_posts_to_v1_messages_with_version_and_key()
    {
        var handler = new Capture(HttpStatusCode.OK, AnthropicOk);
        var endpoint = Endpoint(ProviderKind.AnthropicCompatible, "https://api.deepseek.com/anthropic/", AuthHeaderStyle.XApiKey);
        var client = new AnthropicCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        await client.SendAsync(Ping(), new ModelRef(endpoint.Id, "deepseek-v4"), new ProviderCredential(endpoint.Id, "k2"), default);

        Assert.Equal("https://api.deepseek.com/anthropic/v1/messages", handler.Last!.RequestUri!.ToString());
        Assert.Equal("k2", handler.Last.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", handler.Last.Headers.GetValues("anthropic-version").Single());
    }

    [Fact]
    public async Task Rate_limit_surfaces_status_and_retry_after()
    {
        var handler = new Capture(HttpStatusCode.TooManyRequests, "{}", TimeSpan.FromSeconds(7));
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://api.groq.com/openai/v1/", AuthHeaderStyle.Bearer);
        var client = new OpenAiCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        var ex = await Assert.ThrowsAsync<UpstreamHttpException>(() =>
            client.SendAsync(Ping(), new ModelRef(endpoint.Id, "m"), new ProviderCredential(endpoint.Id, "k"), default));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.Status);
        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
    }

    [Fact]
    public async Task Stream_failure_throws_before_the_first_event()
    {
        var handler = new Capture(HttpStatusCode.ServiceUnavailable, "{}");
        var endpoint = Endpoint(ProviderKind.AnthropicCompatible, "https://api.deepseek.com/anthropic/", AuthHeaderStyle.Bearer);
        var client = new AnthropicCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        var enumerator = client.StreamAsync(Ping(), new ModelRef(endpoint.Id, "m"), new ProviderCredential(endpoint.Id, "k"), default)
            .GetAsyncEnumerator();
        var ex = await Assert.ThrowsAsync<UpstreamHttpException>(async () => await enumerator.MoveNextAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.Status);
    }

    [Fact]
    public async Task Discovery_reads_the_models_list()
    {
        var handler = new Capture(HttpStatusCode.OK, """{"data":[{"id":"b"},{"id":"a"}]}""");
        var discovery = new ModelDiscovery(new HttpClient(handler));
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "http://127.0.0.1:11434/v1/", AuthHeaderStyle.None);

        var ids = await discovery.ListModelIdsAsync(endpoint, "", default);

        Assert.Equal("http://127.0.0.1:11434/v1/models", handler.Last!.RequestUri!.ToString());
        Assert.Equal(["a", "b"], ids);
    }

    [Fact]
    public void Factory_refuses_built_in_kinds()
    {
        var factory = new UpstreamClientFactory(new SingleClientFactory());
        Assert.Throws<ArgumentException>(() => factory.Create(Endpoint(ProviderKind.OpenAI, "https://x/", AuthHeaderStyle.Bearer)));
        Assert.IsType<OpenAiCompatibleUpstreamClient>(factory.Create(Endpoint(ProviderKind.OpenAiCompatible, "https://x/", AuthHeaderStyle.Bearer)));
    }

    private sealed class DateRetry(DateTimeOffset when) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(when);
            return Task.FromResult(response);
        }
    }

    private sealed class Hang : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    [Fact]
    public async Task Base_url_without_trailing_slash_still_posts_to_chat_completions()
    {
        var handler = new Capture(HttpStatusCode.OK, OpenAiOk);
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://api.groq.com/openai/v1", AuthHeaderStyle.Bearer);
        var client = new OpenAiCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        await client.SendAsync(Ping(), new ModelRef(endpoint.Id, "m"), new ProviderCredential(endpoint.Id, "k"), default);

        Assert.Equal("https://api.groq.com/openai/v1/chat/completions", handler.Last!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Anthropic_base_url_without_trailing_slash_still_posts_to_v1_messages()
    {
        var handler = new Capture(HttpStatusCode.OK, AnthropicOk);
        var endpoint = Endpoint(ProviderKind.AnthropicCompatible, "https://api.deepseek.com/anthropic", AuthHeaderStyle.XApiKey);
        var client = new AnthropicCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        await client.SendAsync(Ping(), new ModelRef(endpoint.Id, "m"), new ProviderCredential(endpoint.Id, "k"), default);

        Assert.Equal("https://api.deepseek.com/anthropic/v1/messages", handler.Last!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Discovery_without_trailing_slash_hits_models_under_the_base()
    {
        var handler = new Capture(HttpStatusCode.OK, """{"data":[{"id":"a"}]}""");
        var discovery = new ModelDiscovery(new HttpClient(handler));
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://api.groq.com/openai/v1", AuthHeaderStyle.Bearer);

        await discovery.ListModelIdsAsync(endpoint, "k", default);

        Assert.Equal("https://api.groq.com/openai/v1/models", handler.Last!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Anthropic_discovery_uses_v1_models_and_sends_the_version_header()
    {
        var handler = new Capture(HttpStatusCode.OK, """{"data":[{"id":"x"}]}""");
        var discovery = new ModelDiscovery(new HttpClient(handler));
        var endpoint = Endpoint(ProviderKind.AnthropicCompatible, "https://api.deepseek.com/anthropic", AuthHeaderStyle.XApiKey);

        await discovery.ListModelIdsAsync(endpoint, "k", default);

        Assert.Equal("https://api.deepseek.com/anthropic/v1/models", handler.Last!.RequestUri!.ToString());
        Assert.Equal("2023-06-01", handler.Last.Headers.GetValues("anthropic-version").Single());
        Assert.Equal("k", handler.Last.Headers.GetValues("x-api-key").Single());
    }

    [Fact]
    public async Task Retry_after_as_a_future_date_becomes_a_positive_delay()
    {
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://x/v1/", AuthHeaderStyle.Bearer);
        var client = new OpenAiCompatibleUpstreamClient(new HttpClient(new DateRetry(DateTimeOffset.UtcNow.AddMinutes(5))), endpoint);

        var ex = await Assert.ThrowsAsync<UpstreamHttpException>(() =>
            client.SendAsync(Ping(), new ModelRef(endpoint.Id, "m"), new ProviderCredential(endpoint.Id, "k"), default));

        Assert.InRange(ex.RetryAfter!.Value, TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Retry_after_in_the_past_clamps_to_zero()
    {
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://x/v1/", AuthHeaderStyle.Bearer);
        var client = new OpenAiCompatibleUpstreamClient(new HttpClient(new DateRetry(DateTimeOffset.UtcNow.AddMinutes(-5))), endpoint);

        var ex = await Assert.ThrowsAsync<UpstreamHttpException>(() =>
            client.SendAsync(Ping(), new ModelRef(endpoint.Id, "m"), new ProviderCredential(endpoint.Id, "k"), default));

        Assert.Equal(TimeSpan.Zero, ex.RetryAfter);
    }

    [Fact]
    public async Task Discovery_times_out_with_a_timeout_exception()
    {
        var discovery = new ModelDiscovery(new HttpClient(new Hang()), TimeSpan.FromMilliseconds(50));
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://x/v1/", AuthHeaderStyle.Bearer);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => discovery.ListModelIdsAsync(endpoint, "k", default));
        Assert.Equal("Model list didn't arrive within 15s.", ex.Message);
    }

    [Fact]
    public async Task Discovery_caller_cancellation_is_not_a_timeout()
    {
        var discovery = new ModelDiscovery(new HttpClient(new Hang()));
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://x/v1/", AuthHeaderStyle.Bearer);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => discovery.ListModelIdsAsync(endpoint, "k", cts.Token));
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    [Fact]
    public void The_compatible_handler_does_not_follow_redirects()
    {
        using var handler = CompatibleUpstreamServiceCollectionExtensions.CreatePrimaryHandler();
        Assert.False(handler.AllowAutoRedirect);
    }
}
