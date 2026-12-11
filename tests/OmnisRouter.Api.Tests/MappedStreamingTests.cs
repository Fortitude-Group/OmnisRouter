using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Api.Auth;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;
using OmnisRouter.Upstream.Providers;

namespace OmnisRouter.Api.Tests;

/// <summary>
/// A streamed Opus request through a mapped chain: the first model fails before any byte,
/// the second streams thinking, and the signature comes back tagged with its provider.
/// </summary>
public class MappedStreamingTests
{
    private const string DeepSeekStream = """
        event: message_start
        data: {"type":"message_start","message":{"id":"m","type":"message","role":"assistant","model":"deepseek-v4","content":[],"usage":{"input_tokens":10,"output_tokens":0}}}

        event: content_block_start
        data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"hmm"}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"ds-sig"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":0}

        event: content_block_start
        data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}

        event: content_block_delta
        data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"done"}}

        event: content_block_stop
        data: {"type":"content_block_stop","index":1}

        event: message_delta
        data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}

        event: message_stop
        data: {"type":"message_stop"}


        """;

    private const string AnthropicOk =
        """{"id":"a","type":"message","role":"assistant","model":"claude-opus-5-5","content":[{"type":"text","text":"from-anthropic"}],"stop_reason":"end_turn","usage":{"input_tokens":20,"output_tokens":4}}""";

    private sealed class FakeUpstreams : HttpMessageHandler
    {
        public List<(string Host, string Path, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.Host, request.RequestUri.AbsolutePath, body));
            return request.RequestUri.Host switch
            {
                "groq.test" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") },
                "deepseek.test" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(DeepSeekStream.Replace("\r\n", "\n"), Encoding.UTF8, "text/event-stream"),
                },
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AnthropicOk, Encoding.UTF8, "application/json") },
            };
        }
    }

    private sealed class Factory(FakeUpstreams fake) : OmnisApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(UpstreamClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => fake);
                services.AddHttpClient<IUpstreamClient, AnthropicUpstreamClient>().ConfigurePrimaryHttpMessageHandler(() => fake);
            });
        }
    }

    private static async Task SeedAsync(Factory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
        db.RouterTokens.Add(new RouterToken { Id = "t", TenantId = "default", HashedToken = RouterTokenHasher.Hash("tok"), Name = "t", CreatedAt = DateTimeOffset.UnixEpoch });
        db.ProviderKeys.Add(new ProviderKey { Id = "k", TenantId = "default", Provider = ProviderId.Anthropic, Label = "a", ApiKey = "sk-ant-test", KeyVersion = 1, CreatedAt = DateTimeOffset.UnixEpoch });

        AddProvider(db, "groq", "groq.test", ProviderKind.OpenAiCompatible, "m", ModelCapabilities.Streaming | ModelCapabilities.Tools);
        AddProvider(db, "deepseek", "deepseek.test", ProviderKind.AnthropicCompatible, "deepseek-v4", ModelCapabilities.Streaming | ModelCapabilities.Tools | ModelCapabilities.Thinking, "/anthropic/");
        db.SlotMapEntries.Add(new SlotMapEntry { TenantId = "default", Slot = ClaudeSlot.Opus, Position = 0, ProviderId = ProviderId.Parse("groq"), ModelId = "m" });
        db.SlotMapEntries.Add(new SlotMapEntry { TenantId = "default", Slot = ClaudeSlot.Opus, Position = 1, ProviderId = ProviderId.Parse("deepseek"), ModelId = "deepseek-v4" });

        await db.SaveChangesAsync();
        await factory.Services.GetRequiredService<SlotMapStore>().ReloadAsync(db, default);
    }

    private static void AddProvider(OmnisRouterDbContext db, string id, string host, ProviderKind kind, string model, ModelCapabilities caps, string path = "/v1/")
    {
        var pid = ProviderId.Parse(id);
        db.ProviderEndpoints.Add(new ProviderEndpointRow
        {
            TenantId = "default", Id = pid, Kind = kind, DisplayName = id,
            BaseUrl = $"https://{host}{path}", Auth = AuthHeaderStyle.None,
            Capabilities = caps, FirstByteTimeoutSeconds = 30, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        db.ProviderModels.Add(new ProviderModelRow { TenantId = "default", ProviderId = pid, ModelId = model, InputUsdPerMTok = 0.10m, OutputUsdPerMTok = 0.50m, Source = "manual" });
    }

    private static HttpRequestMessage Post(string json) => new(HttpMethod.Post, "/v1/messages")
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
        Headers = { Authorization = new("Bearer", "tok") },
    };

    private static IEnumerable<(int Index, string Signature)> SignatureDeltas(string sse) =>
        sse.Split('\n')
            .Where(l => l.StartsWith("data: ", StringComparison.Ordinal))
            .Select(l => JsonDocument.Parse(l[6..]).RootElement)
            .Where(e => e.GetProperty("type").GetString() == "content_block_delta"
                && e.GetProperty("delta").GetProperty("type").GetString() == "signature_delta")
            .Select(e => (e.GetProperty("index").GetInt32(), e.GetProperty("delta").GetProperty("signature").GetString()!));

    [Fact]
    public async Task Streamed_opus_falls_back_before_the_first_byte_and_tags_the_thinking_signature()
    {
        var fake = new FakeUpstreams();
        using var factory = new Factory(fake);
        await SeedAsync(factory);

        var response = await factory.CreateClient().SendAsync(Post(
            """{"model":"claude-opus-5-5","stream":true,"max_tokens":50,"thinking":{"type":"enabled","budget_tokens":1000},"messages":[{"role":"user","content":"hi"}]}"""));
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("deepseek/deepseek-v4", response.Headers.GetValues("X-Omnis-Model").Single());
        Assert.Contains("groq/m: skipped: 503", response.Headers.GetValues("X-Omnis-Fallback").Single());
        Assert.Contains("\"text\":\"done\"", text);
        var signature = string.Concat(SignatureDeltas(text).Where(s => s.Index == 0).Select(s => s.Signature));
        Assert.Equal("omnis1.deepseek.ds-sig", signature);

        var deepseek = Assert.Single(fake.Requests, r => r.Host == "deepseek.test");
        Assert.Equal("/anthropic/v1/messages", deepseek.Path);
        Assert.Contains("\"thinking\"", deepseek.Body);

        var entry = await SingleLogEntryAsync(factory);
        Assert.Equal("mapped", entry.Selection);
        Assert.Equal(5, entry.ActualOutputTokens);
    }

    [Fact]
    public async Task A_foreign_thinking_block_is_dropped_when_a_mapped_turn_goes_to_anthropic()
    {
        var fake = new FakeUpstreams();
        using var factory = new Factory(fake);
        await SeedAsync(factory);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
            db.SlotMapEntries.RemoveRange(db.SlotMapEntries);
            db.SlotMapEntries.Add(new SlotMapEntry { TenantId = "default", Slot = ClaudeSlot.Opus, Position = 0, ProviderId = ProviderId.Anthropic, ModelId = "claude-opus-5-5" });
            await db.SaveChangesAsync();
            await factory.Services.GetRequiredService<SlotMapStore>().ReloadAsync(db, default);
        }

        var response = await factory.CreateClient().SendAsync(Post(
            """
            {"model":"claude-opus-5-5","max_tokens":50,"messages":[
              {"role":"user","content":"hi"},
              {"role":"assistant","content":[{"type":"thinking","thinking":"hmm","signature":"omnis1.deepseek.ds-sig"},{"type":"text","text":"done"}]},
              {"role":"user","content":"and now?"}]}
            """));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sent = Assert.Single(fake.Requests, r => r.Host != "deepseek.test" && r.Host != "groq.test");
        Assert.DoesNotContain("\"thinking\"", sent.Body);
        Assert.DoesNotContain("omnis1", sent.Body);
        Assert.Contains("\"done\"", sent.Body);
    }

    [Fact]
    public async Task A_foreign_thinking_block_is_dropped_when_an_unmapped_turn_goes_to_anthropic()
    {
        var fake = new FakeUpstreams();
        using var factory = new Factory(fake);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
            db.RouterTokens.Add(new RouterToken { Id = "t", TenantId = "default", HashedToken = RouterTokenHasher.Hash("tok"), Name = "t", CreatedAt = DateTimeOffset.UnixEpoch });
            db.ProviderKeys.Add(new ProviderKey { Id = "k", TenantId = "default", Provider = ProviderId.Anthropic, Label = "a", ApiKey = "sk-ant-test", KeyVersion = 1, CreatedAt = DateTimeOffset.UnixEpoch });
            await db.SaveChangesAsync();
            await factory.Services.GetRequiredService<SlotMapStore>().ReloadAsync(db, default);
        }

        var response = await factory.CreateClient().SendAsync(Post(
            """
            {"model":"claude-sonnet-4-6","max_tokens":50,"messages":[
              {"role":"user","content":"hi"},
              {"role":"assistant","content":[{"type":"thinking","thinking":"hmm","signature":"omnis1.deepseek.ds-sig"},{"type":"text","text":"done"}]},
              {"role":"user","content":"and now?"}]}
            """));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sent = Assert.Single(fake.Requests);
        Assert.DoesNotContain("\"thinking\"", sent.Body);
        Assert.DoesNotContain("omnis1", sent.Body);
        Assert.Contains("\"done\"", sent.Body);
    }

    private static async Task<DecisionLogEntry> SingleLogEntryAsync(Factory factory)
    {
        using var scope = factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>().DecisionLogEntries.SingleAsync();
    }
}
