using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Upstream.Providers;
using OmnisRouter.Api.Auth;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Core.Model;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;

namespace OmnisRouter.Api.Tests;

public class ModelMappingEndpointTests
{
    private static HttpClient Client(OmnisApiFactory factory)
    {
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
            db.RouterTokens.Add(new RouterToken { Id = "t", TenantId = "default", HashedToken = RouterTokenHasher.Hash("tok"), Name = "t", CreatedAt = DateTimeOffset.UnixEpoch });
            db.SaveChanges();
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "tok");
        return client;
    }

    private static Task<HttpResponseMessage> Patch(HttpClient client, string url, object body) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Patch, url) { Content = JsonContent.Create(body) });

    [Fact]
    public async Task Presets_are_listed()
    {
        using var factory = new OmnisApiFactory();
        var presets = await Client(factory).GetFromJsonAsync<JsonElement>("/v1/presets");
        Assert.Contains(presets.EnumerateArray(), p => p.GetProperty("id").GetString() == "ollama");
    }

    [Fact]
    public async Task Add_from_preset_then_map_a_slot_then_delete()
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);

        var created = await client.PostAsJsonAsync("/v1/providers", new { preset_id = "ollama" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var providers = await client.GetFromJsonAsync<JsonElement>("/v1/providers");
        var ollama = providers.EnumerateArray().Single(p => p.GetProperty("id").GetString() == "ollama");
        Assert.False(ollama.GetProperty("built_in").GetBoolean());
        Assert.Contains(providers.EnumerateArray(), p => p.GetProperty("id").GetString() == "anthropic" && p.GetProperty("built_in").GetBoolean());

        var put = await client.PutAsJsonAsync("/v1/slots", new { haiku = new[] { "ollama/qwen3-coder:14b" } });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.True(factory.Services.GetRequiredService<SlotMapStore>().Current.Chains.ContainsKey(ClaudeSlot.Haiku));

        var slots = await client.GetFromJsonAsync<JsonElement>("/v1/slots");
        Assert.Equal("ollama/qwen3-coder:14b", slots.GetProperty("haiku")[0].GetString());
        Assert.Equal(0, slots.GetProperty("opus").GetArrayLength());

        var deleted = await client.DeleteAsync("/v1/providers/ollama");
        var body = await deleted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, body.GetProperty("removed_slot_entries").GetInt32());
        Assert.False(factory.Services.GetRequiredService<SlotMapStore>().Current.Chains.ContainsKey(ClaudeSlot.Haiku));
    }

    [Theory]
    [InlineData("""{"haiku":["nope/model"]}""")]
    [InlineData("""{"haiku":["no-slash"]}""")]
    [InlineData("""{"haiku":["anthropic/a","anthropic/b","anthropic/c","anthropic/d","anthropic/e","anthropic/f"]}""")]
    [InlineData("""{"haiku":["anthropic/a","anthropic/a"]}""")]
    [InlineData("""{"turbo":["anthropic/a"]}""")]
    [InlineData("""{"0":["anthropic/a"]}""")]
    [InlineData("""{"haiku":[1]}""")]
    [InlineData("""{"haiku":[null]}""")]
    [InlineData("""{"haiku":["anthropic/caf\u00e9"]}""")]
    [InlineData("""{"haiku":["anthropic/a\r\nX-Evil: 1"]}""")]
    [InlineData("""{"haiku":["anthropic/a\u0001b"]}""")]
    public async Task Bad_slot_maps_are_rejected(string json)
    {
        using var factory = new OmnisApiFactory();
        var response = await Client(factory).PutAsync("/v1/slots", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Custom_provider_needs_every_field_and_cannot_shadow_a_built_in()
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/v1/providers", new { id = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/v1/providers",
            new { id = "openai", kind = "openai_compatible", display_name = "x", base_url = "https://x.test/v1/", auth = "bearer" })).StatusCode);

        var ok = await client.PostAsJsonAsync("/v1/providers",
            new { id = "my-vllm", kind = "openai_compatible", display_name = "My vLLM", base_url = "https://vllm.test/v1/", auth = "bearer", api_key = "secret" });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var created = await ok.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(created.GetProperty("has_key").GetBoolean());
        Assert.DoesNotContain("secret", await ok.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/v1/providers",
            new { id = "my-vllm", kind = "openai_compatible", display_name = "x", base_url = "https://vllm.test/v1/", auth = "bearer" })).StatusCode);
    }

    [Fact]
    public async Task Keys_accept_added_providers()
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);
        await client.PostAsJsonAsync("/v1/providers", new { preset_id = "groq" });

        var key = await client.PostAsJsonAsync("/v1/keys", new { provider = "groq", label = "g", api_key = "gsk" });
        Assert.Equal(HttpStatusCode.Created, key.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/v1/keys", new { provider = "unknown", label = "u", api_key = "k" })).StatusCode);
    }

    [Fact]
    public async Task Base_url_without_a_trailing_slash_is_stored_with_one_and_patch_edits_it()
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);

        var created = await client.PostAsJsonAsync("/v1/providers",
            new { id = "my-vllm", kind = "openai_compatible", display_name = "My vLLM", base_url = "https://vllm.test/v1", auth = "none" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("https://vllm.test/v1/", (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("base_url").GetString());

        var patched = await Patch(client, "/v1/providers/my-vllm",
            new { display_name = "Renamed", base_url = "https://other.test/v1", first_byte_timeout_seconds = 90 });
        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        var body = await patched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Renamed", body.GetProperty("display_name").GetString());
        Assert.Equal("https://other.test/v1/", body.GetProperty("base_url").GetString());
        Assert.Equal(90, body.GetProperty("first_byte_timeout_seconds").GetInt32());

        Assert.Equal(HttpStatusCode.BadRequest, (await Patch(client, "/v1/providers/my-vllm", new { base_url = "ftp://x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Patch(client, "/v1/providers/ghost", new { display_name = "x" })).StatusCode);
    }

    [Fact]
    public async Task Built_in_providers_list_catalogue_models_with_per_million_prices()
    {
        using var factory = new OmnisApiFactory();
        var providers = await Client(factory).GetFromJsonAsync<JsonElement>("/v1/providers");
        var anthropic = providers.EnumerateArray().First();
        Assert.Equal("anthropic", anthropic.GetProperty("id").GetString());
        var priced = anthropic.GetProperty("models").EnumerateArray().First(m => m.GetProperty("input_usd_per_mtok").ValueKind == JsonValueKind.Number);
        Assert.Equal("catalog", priced.GetProperty("source").GetString());
        Assert.True(priced.GetProperty("input_usd_per_mtok").GetDecimal() >= 0.1m);
    }

    private sealed class StubDiscovery : IModelDiscovery
    {
        public Exception? Throw { get; set; }

        public string[] Ids { get; set; } = ["m-new", "m-old"];

        public Task<IReadOnlyList<string>> ListModelIdsAsync(ProviderEndpoint endpoint, string apiKey, CancellationToken ct) =>
            Throw is { } ex ? Task.FromException<IReadOnlyList<string>>(ex) : Task.FromResult<IReadOnlyList<string>>(Ids);
    }

    private sealed class StubClient(Exception? failure) : IUpstreamClient
    {
        public ProviderId Provider => ProviderId.Parse("stub");

        public Task<ChatResponse> SendAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
            failure is null ? Task.FromResult(new ChatResponse { Content = [new TextPart("pong")] }) : Task.FromException<ChatResponse>(failure);

        public IAsyncEnumerable<NeutralStreamEvent> StreamAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubbedFactory(StubDiscovery discovery, Exception? clientFailure) : OmnisApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IModelDiscovery>();
                services.AddSingleton<IModelDiscovery>(discovery);
                services.RemoveAll<IUpstreamClientFactory>();
                services.AddSingleton<IUpstreamClientFactory>(new StubFactory(clientFailure));
            });
        }
    }

    private sealed class StubFactory(Exception? failure) : IUpstreamClientFactory
    {
        public IUpstreamClient Create(ProviderEndpoint endpoint) => new StubClient(failure);
    }

    [Fact]
    public async Task Refresh_adds_new_models_and_never_overwrites_prices()
    {
        using var factory = new StubbedFactory(new StubDiscovery(), null);
        var client = Client(factory);
        await client.PostAsJsonAsync("/v1/providers", new { id = "lan", kind = "openai_compatible", display_name = "LAN", base_url = "http://localhost:8000/v1/", auth = "none" });

        var refreshed = await client.PostAsync("/v1/providers/lan/models/refresh", null);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var models = (await refreshed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("models").EnumerateArray().ToList();
        Assert.Equal(2, models.Count);
        Assert.All(models, m => Assert.Equal(0m, m.GetProperty("input_usd_per_mtok").GetDecimal()));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
            db.ProviderModels.Single(m => m.ModelId == "m-old").InputUsdPerMTok = 7m;
            db.SaveChanges();
        }

        var again = await (await client.PostAsync("/v1/providers/lan/models/refresh", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(7m, again.GetProperty("models").EnumerateArray().Single(m => m.GetProperty("id").GetString() == "m-old").GetProperty("input_usd_per_mtok").GetDecimal());
    }

    [Fact]
    public async Task Refresh_maps_an_unreachable_or_slow_endpoint_to_502()
    {
        var discovery = new StubDiscovery { Throw = new HttpRequestException("connection refused") };
        using var factory = new StubbedFactory(discovery, null);
        var client = Client(factory);
        await client.PostAsJsonAsync("/v1/providers", new { id = "lan", kind = "openai_compatible", display_name = "LAN", base_url = "http://localhost:8000/v1/", auth = "none" });

        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsync("/v1/providers/lan/models/refresh", null)).StatusCode);

        discovery.Throw = new TimeoutException("slow");
        var slow = await client.PostAsync("/v1/providers/lan/models/refresh", null);
        Assert.Equal(HttpStatusCode.BadGateway, slow.StatusCode);
        Assert.Contains("didn't answer in time", await slow.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Refresh_without_a_key_for_a_keyed_provider_is_a_400()
    {
        using var factory = new StubbedFactory(new StubDiscovery(), null);
        var client = Client(factory);
        await client.PostAsJsonAsync("/v1/providers", new { id = "cloud", kind = "openai_compatible", display_name = "Cloud", base_url = "https://c.test/v1/", auth = "bearer" });
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/v1/providers/cloud/models/refresh", null)).StatusCode);
    }

    [Fact]
    public async Task Test_reports_success_and_failure_without_throwing()
    {
        using (var ok = new StubbedFactory(new StubDiscovery(), null))
        {
            var client = Client(ok);
            await client.PostAsJsonAsync("/v1/providers", new { id = "lan", kind = "openai_compatible", display_name = "LAN", base_url = "http://localhost:8000/v1/", auth = "none" });
            var result = await (await client.PostAsJsonAsync("/v1/providers/lan/test", new { model = "m1" })).Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(result.GetProperty("ok").GetBoolean());
            Assert.Equal("m1", result.GetProperty("model").GetString());

            var noModel = await client.PostAsync("/v1/providers/lan/test", null);
            Assert.Equal(HttpStatusCode.BadRequest, noModel.StatusCode);
        }

        using var bad = new StubbedFactory(new StubDiscovery(), new HttpRequestException("boom"));
        var badClient = Client(bad);
        await badClient.PostAsJsonAsync("/v1/providers", new { id = "lan", kind = "openai_compatible", display_name = "LAN", base_url = "http://localhost:8000/v1/", auth = "none" });
        var failed = await (await badClient.PostAsJsonAsync("/v1/providers/lan/test", new { model = "m1" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(failed.GetProperty("ok").GetBoolean());
        Assert.Equal("boom", failed.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("""{"model":"m1"}""", "m1")]
    [InlineData("", null)]
    public async Task An_optional_body_is_read_when_it_arrives_chunked_with_no_content_length(string json, string? model)
    {
        // Kestrel gives a chunked request (the CLI's JsonContent) no Content-Length. The in-memory
        // test server fills one in, so this builds the request by hand.
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
        http.Request.ContentType = "application/json";
        Assert.Null(http.Request.ContentLength);

        var body = await OmnisRouter.Api.Endpoints.ModelMappingEndpoints.ReadBodyAsync(http, CancellationToken.None, allowEmpty: true);

        Assert.Equal(model, body.TryGetProperty("model", out var m) ? m.GetString() : null);
    }

    [Fact]
    public async Task A_slot_named_twice_is_rejected_and_the_previous_map_survives()
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/v1/slots", new { haiku = new[] { "anthropic/a" } })).StatusCode);

        var response = await client.PutAsync("/v1/slots", new StringContent(
            """{"haiku":["anthropic/b"],"Haiku":["anthropic/c"]}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var slots = await client.GetFromJsonAsync<JsonElement>("/v1/slots");
        Assert.Equal("anthropic/a", slots.GetProperty("haiku")[0].GetString());
        Assert.Equal(1, slots.GetProperty("haiku").GetArrayLength());
        var chain = factory.Services.GetRequiredService<SlotMapStore>().Current.Chains[ClaudeSlot.Haiku];
        Assert.Equal("a", Assert.Single(chain).ModelId);
    }

    [Fact]
    public async Task A_bracketed_ipv6_loopback_gets_the_local_timeout()
    {
        using var factory = new OmnisApiFactory();
        var created = await Client(factory).PostAsJsonAsync("/v1/providers",
            new { id = "v6", kind = "openai_compatible", display_name = "v6", base_url = "http://[::1]:8000/v1/", auth = "none" });
        Assert.Equal(120, (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("first_byte_timeout_seconds").GetInt32());
    }

    [Theory]
    [InlineData("""{"first_byte_timeout_seconds":"abc"}""")]
    [InlineData("""{"first_byte_timeout_seconds":1.5}""")]
    [InlineData("""{"display_name":""}""")]
    [InlineData("""{"display_name":5}""")]
    public async Task Bad_patch_values_are_rejected(string json)
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);
        await client.PostAsJsonAsync("/v1/providers", new { id = "lan", kind = "openai_compatible", display_name = "LAN", base_url = "http://localhost:8000/v1/", auth = "none" });
        var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Patch, "/v1/providers/lan")
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Refresh_dedups_model_ids_case_insensitively()
    {
        var discovery = new StubDiscovery { Ids = ["Foo", "foo", "Bar"] };
        using var factory = new StubbedFactory(discovery, null);
        var client = Client(factory);
        await client.PostAsJsonAsync("/v1/providers", new { id = "lan", kind = "openai_compatible", display_name = "LAN", base_url = "http://localhost:8000/v1/", auth = "none" });

        var refreshed = await client.PostAsync("/v1/providers/lan/models/refresh", null);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Equal(2, (await refreshed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("models").GetArrayLength());

        discovery.Ids = ["FOO"];
        var again = await client.PostAsync("/v1/providers/lan/models/refresh", null);
        Assert.Equal(2, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("models").GetArrayLength());
    }

    /// <summary>Stands in for a caller who hangs up straight after the write is committed.</summary>
    private sealed class HangUpAfterCommit : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public CancellationTokenSource? Current { get; set; }

        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Current?.Cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class HangUpFactory(HangUpAfterCommit hangUp) : OmnisApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.ConfigureDbContext<OmnisRouterDbContext>(o => o.AddInterceptors(hangUp));
                services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter>(new AbortableRequests(hangUp));
            });
        }
    }

    private sealed class AbortableRequests(HangUpAfterCommit hangUp) : Microsoft.AspNetCore.Hosting.IStartupFilter
    {
        public Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> Configure(Action<Microsoft.AspNetCore.Builder.IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, inner) =>
            {
                using var cts = new CancellationTokenSource();
                hangUp.Current = cts;
                context.RequestAborted = cts.Token;
                await inner(context);
            });
            next(app);
        };
    }

    [Fact]
    public async Task A_slot_write_still_reloads_the_map_when_the_caller_hangs_up_after_commit()
    {
        var hangUp = new HangUpAfterCommit();
        using var factory = new HangUpFactory(hangUp);
        var client = Client(factory);

        try
        {
            await client.PutAsJsonAsync("/v1/slots", new { haiku = new[] { "anthropic/claude-haiku-4-5" } });
        }
        catch (OperationCanceledException)
        {
            // The response itself may be lost. The map must still be current.
        }

        Assert.True(factory.Services.GetRequiredService<SlotMapStore>().Current.Chains.ContainsKey(ClaudeSlot.Haiku));
    }

    [Fact]
    public async Task Test_hides_the_text_of_an_internal_error()
    {
        using var factory = new StubbedFactory(new StubDiscovery(), new InvalidOperationException("secret internals"));
        var client = Client(factory);
        await client.PostAsJsonAsync("/v1/providers", new { id = "lan", kind = "openai_compatible", display_name = "LAN", base_url = "http://localhost:8000/v1/", auth = "none" });
        var failed = await (await client.PostAsJsonAsync("/v1/providers/lan/test", new { model = "m1" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(failed.GetProperty("ok").GetBoolean());
        Assert.DoesNotContain("secret", failed.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Provider_and_key_api_keys_are_trimmed_and_control_characters_refused()
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/v1/providers",
            new { id = "cloud", kind = "openai_compatible", display_name = "Cloud", base_url = "https://c.test/v1/", auth = "bearer", api_key = "  sk-cloud \n" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/v1/providers",
            new { id = "cloud2", kind = "openai_compatible", display_name = "Cloud2", base_url = "https://c.test/v1/", auth = "bearer", api_key = "sk-a\u0001b" })).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/v1/keys", new { provider = "openai", label = "o", api_key = "\tsk-openai  " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/v1/keys", new { provider = "openai", label = "o", api_key = "sk-a\rb" })).StatusCode);

        using var scope = factory.Services.CreateScope();
        var keys = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>().ProviderKeys.ToList();
        Assert.Equal(["sk-cloud", "sk-openai"], keys.Select(k => k.ApiKey).Order(StringComparer.Ordinal));
    }
}
