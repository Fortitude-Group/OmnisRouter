using System.Net;
using System.Text;
using OmnisRouter.LocalProxy;

namespace OmnisRouter.LocalProxy.Tests;

public class ModelMappingClientTests
{
    private sealed class Stub(string json, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static RouterManagementClient Client(Stub stub) =>
        new(new HttpClient(stub) { BaseAddress = new Uri("http://127.0.0.1:8787") }, "tok");

    private const string ProviderJson = """{"id":"groq","built_in":false,"kind":"openai_compatible","display_name":"Groq","base_url":"https://api.groq.com/openai/v1/","auth":"bearer","preset_id":"groq","first_byte_timeout_seconds":30,"has_key":true,"models":[{"id":"llama","input_usd_per_mtok":0.11,"output_usd_per_mtok":null,"source":"preset"}]}""";

    [Fact]
    public async Task Lists_providers_with_models()
    {
        var stub = new Stub($"[{ProviderJson}]");
        var providers = await Client(stub).ListProvidersAsync();

        var groq = Assert.Single(providers);
        Assert.True(groq.HasKey);
        Assert.Equal(0.11m, groq.Models[0].InputUsdPerMTok);
        Assert.Null(groq.Models[0].OutputUsdPerMTok);
        Assert.Equal("Bearer tok", stub.Last!.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Lists_presets()
    {
        var stub = new Stub("""[{"id":"groq","display_name":"Groq","kind":"openai_compatible","base_url":"https://api.groq.com/openai/v1/","auth":"bearer","key_url":"https://console.groq.com/keys","models":[]}]""");
        var preset = Assert.Single(await Client(stub).ListPresetsAsync());
        Assert.Equal("Groq", preset.DisplayName);
        Assert.Equal("https://console.groq.com/keys", preset.KeyUrl);
        Assert.Equal("/v1/presets", stub.Last!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Puts_slots_as_lowercase_lists()
    {
        var stub = new Stub("""{"fable":[],"opus":[],"sonnet":[],"haiku":["ollama/q"]}""");
        var result = await Client(stub).PutSlotsAsync(new Dictionary<string, IReadOnlyList<string>> { ["haiku"] = ["ollama/q"] });

        Assert.Equal(HttpMethod.Put, stub.Last!.Method);
        Assert.Contains("\"haiku\":[\"ollama/q\"]", stub.LastBody);
        Assert.Equal(["ollama/q"], result["haiku"]);
    }

    [Fact]
    public async Task Gets_slots()
    {
        var stub = new Stub("""{"fable":[],"opus":["a/b"],"sonnet":[],"haiku":[]}""");
        var slots = await Client(stub).GetSlotsAsync();
        Assert.Equal(["a/b"], slots["opus"]);
        Assert.Equal("/v1/slots", stub.Last!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Never_echoes_the_key_in_the_url()
    {
        var stub = new Stub(ProviderJson, HttpStatusCode.Created);
        await Client(stub).AddProviderFromPresetAsync("groq", "gsk-secret");
        Assert.Contains("gsk-secret", stub.LastBody); // sent to the router, which is the point
        Assert.Contains("\"preset_id\":\"groq\"", stub.LastBody);
        Assert.DoesNotContain("gsk-secret", stub.Last!.RequestUri!.ToString());
    }

    [Fact]
    public async Task Adds_a_custom_provider()
    {
        var stub = new Stub(ProviderJson, HttpStatusCode.Created);
        await Client(stub).AddCustomProviderAsync("mine", "openai_compatible", "Mine", "http://localhost:1234/v1", "none", null);
        Assert.Equal(HttpMethod.Post, stub.Last!.Method);
        Assert.Contains("\"base_url\":\"http://localhost:1234/v1\"", stub.LastBody);
        Assert.Contains("\"kind\":\"openai_compatible\"", stub.LastBody);
    }

    [Fact]
    public async Task Removes_a_provider_and_returns_the_slot_count()
    {
        var stub = new Stub("""{"removed_slot_entries":2}""");
        var removed = await Client(stub).RemoveProviderAsync("groq");
        Assert.Equal(2, removed);
        Assert.Equal(HttpMethod.Delete, stub.Last!.Method);
        Assert.Equal("/v1/providers/groq", stub.Last.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Refreshes_models()
    {
        var stub = new Stub(ProviderJson);
        var provider = await Client(stub).RefreshModelsAsync("groq");
        Assert.Equal("groq", provider.Id);
        Assert.Equal("/v1/providers/groq/models/refresh", stub.Last!.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task Tests_a_provider()
    {
        var stub = new Stub("""{"ok":false,"model":"m","latency_ms":12,"error":"401 Unauthorized"}""");
        var result = await Client(stub).TestProviderAsync("groq", "m");
        Assert.False(result.Ok);
        Assert.Equal(12, result.LatencyMs);
        Assert.Equal("401 Unauthorized", result.Error);
        Assert.Contains("\"model\":\"m\"", stub.LastBody);
    }

    [Fact]
    public async Task Surfaces_a_502_from_refresh()
    {
        var stub = new Stub("""{"error":{"code":"upstream_unreachable"}}""", HttpStatusCode.BadGateway);
        var ex = await Assert.ThrowsAsync<RouterApiException>(() => Client(stub).RefreshModelsAsync("groq"));
        Assert.Contains("502", ex.Message);
    }

    [Fact]
    public async Task A_key_for_any_provider_is_left_to_the_router_to_validate()
    {
        var stub = new Stub("""{"id":"k1","provider":"groq","label":"l","created_at":"2026-01-01T00:00:00Z","last_used_at":null}""", HttpStatusCode.Created);
        var key = await Client(stub).CreateKeyAsync("groq", "l", "gsk-x");
        Assert.Equal("groq", key.Provider);
    }

    [Theory]
    [InlineData(null, 0.5, "unpriced")]
    [InlineData(0.0, 0.0, "free")]
    [InlineData(0.11, 0.34, "$0.11 / $0.34 per M")]
    public void Price_tag_reads_plainly(double? input, double? output, string expected)
    {
        var model = new ProviderModelInfo("m", (decimal?)input, (decimal?)output, "preset");
        Assert.Equal(expected, model.PriceTag(local: false));
    }

    [Fact]
    public void Free_local_models_say_local()
    {
        Assert.Equal("local", new ProviderModelInfo("m", 0m, 0m, "discovered").PriceTag(local: true));
    }
}

public class RouterApiExceptionTests
{
    private sealed class Fixed(string body, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static RouterManagementClient Client(string body, HttpStatusCode status) =>
        new(new HttpClient(new Fixed(body, status)) { BaseAddress = new Uri("http://127.0.0.1:8787") }, "tok");

    [Theory]
    [InlineData(400, "invalid_request", "bad")]
    [InlineData(502, "upstream_unreachable", "down")]
    public async Task Parses_the_error_envelope(int status, string code, string message)
    {
        var ex = await Assert.ThrowsAsync<RouterApiException>(() =>
            Client("{\"error\":{\"code\":\"" + code + "\",\"message\":\"" + message + "\"}}", (HttpStatusCode)status).GetSlotsAsync());
        Assert.Equal(status, ex.Status);
        Assert.Equal(code, ex.Code);
        Assert.Equal(message, ex.ServerMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("{\"error\":\"flat\"}")]
    public async Task Falls_back_to_the_raw_status(string body)
    {
        var ex = await Assert.ThrowsAsync<RouterApiException>(() => Client(body, HttpStatusCode.Unauthorized).GetSlotsAsync());
        Assert.Equal(401, ex.Status);
        Assert.Equal("401", ex.Code);
    }

    [Fact]
    public async Task Create_key_rejects_a_blank_provider()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Client("{}", HttpStatusCode.OK).CreateKeyAsync(" ", "l", "k"));
    }
}
