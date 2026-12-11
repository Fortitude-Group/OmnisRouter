using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Api.Auth;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Core.Model;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;
using OmnisRouter.Upstream.Providers;

namespace OmnisRouter.Api.Tests;

public class MappedRoutingTests
{
    private const string OpenAiOk =
        """{"id":"x","object":"chat.completion","created":0,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"from-groq"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1000,"completion_tokens":100,"total_tokens":1100}}""";

    private static readonly string OpenAiStream = string.Concat(
        new[]
        {
            """{"id":"x","object":"chat.completion.chunk","created":0,"model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"from-"},"finish_reason":null}]}""",
            """{"id":"x","object":"chat.completion.chunk","created":0,"model":"m","choices":[{"index":0,"delta":{"content":"stream"},"finish_reason":null}]}""",
            """{"id":"x","object":"chat.completion.chunk","created":0,"model":"m","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""",
            """{"id":"x","object":"chat.completion.chunk","created":0,"model":"m","choices":[],"usage":{"prompt_tokens":1000,"completion_tokens":100,"total_tokens":1100}}""",
            "[DONE]",
        }.Select(line => $"data: {line}\n\n"));

    private sealed class FakeProviders : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];
        public List<string?> Auth { get; } = [];
        public HttpStatusCode GroqStatus { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            Auth.Add(request.Headers.Authorization?.ToString());
            if (request.RequestUri.Host == "groq.test" && GroqStatus != HttpStatusCode.OK)
            {
                var limited = new HttpResponseMessage(GroqStatus) { Content = new StringContent("{}") };
                limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(41));
                return limited;
            }

            var sent = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return sent.Contains("\"stream\":true", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OpenAiStream, Encoding.UTF8, "text/event-stream") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(OpenAiOk, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(FakeProviders fake) : OmnisApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(UpstreamClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => fake));
        }
    }

    private static async Task SeedAsync(Factory factory, params (string Id, string Host)[] chain)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
        db.RouterTokens.Add(new RouterToken { Id = "t", TenantId = "default", HashedToken = RouterTokenHasher.Hash("tok"), Name = "t", CreatedAt = DateTimeOffset.UnixEpoch });
        var position = 0;
        foreach (var (id, host) in chain)
        {
            var pid = ProviderId.Parse(id);
            db.ProviderEndpoints.Add(new ProviderEndpointRow
            {
                TenantId = "default", Id = pid, Kind = ProviderKind.OpenAiCompatible, DisplayName = id,
                BaseUrl = $"https://{host}/v1/", Auth = AuthHeaderStyle.None,
                Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools, FirstByteTimeoutSeconds = 30,
                CreatedAt = DateTimeOffset.UnixEpoch,
            });
            db.ProviderModels.Add(new ProviderModelRow { TenantId = "default", ProviderId = pid, ModelId = "m", InputUsdPerMTok = 0.10m, OutputUsdPerMTok = 0.50m, Source = "manual" });
            db.SlotMapEntries.Add(new SlotMapEntry { TenantId = "default", Slot = ClaudeSlot.Haiku, Position = position++, ProviderId = pid, ModelId = "m" });
        }

        await db.SaveChangesAsync();
        await factory.Services.GetRequiredService<SlotMapStore>().ReloadAsync(db, default);
    }

    private static HttpRequestMessage Messages(string model, bool stream = false) => new(HttpMethod.Post, "/v1/messages")
    {
        Content = new StringContent(
            $$"""{"model":"{{model}}","max_tokens":50,"stream":{{(stream ? "true" : "false")}},"messages":[{"role":"user","content":"hi"}]}""",
            Encoding.UTF8, "application/json"),
        Headers = { Authorization = new("Bearer", "tok") },
    };

    [Fact]
    public async Task Mapped_haiku_goes_to_the_mapped_provider_with_no_anthropic_key()
    {
        var fake = new FakeProviders();
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"));

        var response = await factory.CreateClient().SendAsync(Messages("claude-haiku-4-5"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("mapped", response.Headers.GetValues("X-Omnis-Selection").Single());
        Assert.Equal("claude-haiku-4-5", response.Headers.GetValues("X-Omnis-Requested-Model").Single());
        Assert.Equal("groq/m", response.Headers.GetValues("X-Omnis-Model").Single());
        Assert.Equal(["groq.test"], fake.Hosts);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("from-groq", body.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Rate_limited_first_model_falls_back_and_the_trail_is_logged()
    {
        var fake = new FakeProviders { GroqStatus = HttpStatusCode.TooManyRequests };
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"), ("nim", "nim.test"));

        var response = await factory.CreateClient().SendAsync(Messages("claude-haiku-4-5-20251001"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nim/m", response.Headers.GetValues("X-Omnis-Model").Single());
        Assert.Contains("groq/m: skipped: 429, benched 41s", response.Headers.GetValues("X-Omnis-Fallback").Single());

        using var scope = factory.Services.CreateScope();
        var entry = await scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>().DecisionLogEntries.SingleAsync();
        Assert.Equal("mapped", entry.Selection);
        Assert.Equal(0m, entry.ActualCostDeltaVsBigUsd);
        Assert.Equal((1000 * 0.10m + 100 * 0.50m) / 1_000_000m, entry.ActualCostUsd);
        Assert.NotNull(entry.MappedSavingUsd);
        Assert.True(entry.MappedSavingUsd > 0m);
        Assert.Contains("nim/m: answered", entry.FallbackTrail);
    }

    [Fact]
    public async Task Streamed_mapped_request_falls_back_and_logs_when_the_stream_ends()
    {
        var fake = new FakeProviders { GroqStatus = HttpStatusCode.TooManyRequests };
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"), ("nim", "nim.test"));

        var response = await factory.CreateClient().SendAsync(Messages("claude-haiku-4-5", stream: true));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("mapped", response.Headers.GetValues("X-Omnis-Selection").Single());
        Assert.Equal("nim/m", response.Headers.GetValues("X-Omnis-Model").Single());
        Assert.Contains("from-", text);
        Assert.Contains("stream", text);

        using var scope = factory.Services.CreateScope();
        var entry = await scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>().DecisionLogEntries.SingleAsync();
        Assert.Equal("mapped", entry.Selection);
        Assert.Equal(1000, entry.ActualInputTokens);
        Assert.Equal((1000 * 0.10m + 100 * 0.50m) / 1_000_000m, entry.ActualCostUsd);
        Assert.True(entry.MappedSavingUsd > 0m);
    }

    [Fact]
    public async Task Everything_failing_is_a_503_listing_the_trail()
    {
        var fake = new FakeProviders { GroqStatus = HttpStatusCode.TooManyRequests };
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"));

        var response = await factory.CreateClient().SendAsync(Messages("claude-haiku-4-5"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("no_mapped_model_available", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unmapped_slot_still_uses_the_scorer()
    {
        var fake = new FakeProviders();
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"));

        var response = await factory.CreateClient().SendAsync(Messages("claude-opus-5-5"));

        // No built-in key is configured, so the scorer path reports that, and nothing reached the fake.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("no_routable_models", await response.Content.ReadAsStringAsync());
        Assert.Empty(fake.Hosts);
    }

    [Fact]
    public async Task Keyed_provider_sends_its_key()
    {
        var fake = new FakeProviders();
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"));
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
            var row = await db.ProviderEndpoints.SingleAsync();
            row.Auth = AuthHeaderStyle.Bearer;
            db.ProviderKeys.Add(new ProviderKey { Id = "k", TenantId = "default", Provider = ProviderId.Parse("groq"), Label = "g", ApiKey = "gsk-test", KeyVersion = 1, CreatedAt = DateTimeOffset.UnixEpoch });
            await db.SaveChangesAsync();
            await factory.Services.GetRequiredService<SlotMapStore>().ReloadAsync(db, default);
        }

        var response = await factory.CreateClient().SendAsync(Messages("claude-haiku-4-5"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Bearer gsk-test", fake.Auth);
    }
}
