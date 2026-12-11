using OmnisRouter.Adapters.Anthropic;
using OmnisRouter.Adapters.Gemini;
using OmnisRouter.Adapters.OpenAI;
using OmnisRouter.Api.Auth;
using OmnisRouter.Api.Endpoints;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Api.Middleware;
using OmnisRouter.Api.Routing;
using Microsoft.EntityFrameworkCore;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Routing;
using OmnisRouter.Routing.Guardrails;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;
using OmnisRouter.Store.Pricing;
using OmnisRouter.Telemetry;
using OmnisRouter.Telemetry.Redaction;
using OmnisRouter.Vigil;
using OmnisRouter.Upstream.Providers;
using OmnisRouter.Upstream.Security;

// One tool, two modes. `omnisrouter collect` observes a flat-rate Claude subscription by reading
// its local transcripts, instead of routing API traffic. It runs and exits before the web host.
if (args.Length > 0 && args[0] == "collect")
{
    Environment.Exit(await OmnisRouter.Api.Collect.ConsoleCollectRunner.RunAsync(args[1..]));
}

if (OmnisRouter.Api.Cli.ModelsCommand.Handles(args))
{
    Environment.Exit(await OmnisRouter.Api.Cli.ModelsCommand.RunAsync(args, Console.Out, Console.Error, Environment.GetEnvironmentVariable));
}

var builder = WebApplication.CreateBuilder(args);

// Foundation services. Each extension owns its own registrations —
// AddOmnisStore also registers OmnisRouterDbContext + IDecisionLog.
builder.Services.AddOmnisByok(o =>
{
    var keyPath = builder.Configuration["Byok:MasterKeyPath"];
    if (!string.IsNullOrWhiteSpace(keyPath))
    {
        o.KeyFilePath = keyPath;
    }
});
builder.Services.AddOmnisStore(builder.Configuration);
builder.Services.AddOmnisPricing(o =>
    o.PricingDirectory = RepoLocator.Resolve(Path.Combine("config", "pricing")));

// Cache hygiene: measure prompt-cache waste in the request path (measurement default-on, content-free;
// byte-mutating fixes opt-in per class). The service is a singleton — its lineage cache is shared state.
builder.Services.AddSingleton(
    builder.Configuration.GetSection(OmnisRouter.CacheHygiene.CacheHygieneOptions.SectionName)
        .Get<OmnisRouter.CacheHygiene.CacheHygieneOptions>() ?? new OmnisRouter.CacheHygiene.CacheHygieneOptions());
builder.Services.AddSingleton(new OmnisRouter.CacheHygiene.CacheHygieneTally());
builder.Services.AddSingleton(sp => new OmnisRouter.CacheHygiene.CacheHygieneService(
    sp.GetRequiredService<OmnisRouter.Core.Abstractions.IPricingBook>(),
    sp.GetRequiredService<OmnisRouter.CacheHygiene.CacheHygieneOptions>(),
    sp.GetService<OmnisRouter.CacheHygiene.IFixPolicy>(),
    sp.GetRequiredService<OmnisRouter.CacheHygiene.CacheHygieneTally>()));
builder.AddOmnisTelemetry();

// Optional OmnisVigil integration (paid control plane): off unless the OmnisVigil section enables it.
builder.Services.AddOmnisVigil(builder.Configuration);

// Belt-and-suspenders: scrub any accidental secret/prompt from log output (FR-014).
builder.Services.AddOmnisRedaction();

// Routing pipeline — model catalog + embedder + routing model + cluster-scorer policy.
builder.Services.AddOmnisRouting(builder.Configuration, requireOnnxEmbedder: builder.Environment.IsProduction());

// Capability guardrails + session pinning (US4).
builder.Services.AddOmnisRoutingGuards();

// Client-format adapters (ingress/egress) — all three formats.
builder.Services.AddSingleton<IFormatAdapter, OpenAiAdapter>();
builder.Services.AddSingleton<IFormatAdapter, AnthropicAdapter>();
builder.Services.AddSingleton<IFormatAdapter, GeminiAdapter>();

// Upstream provider clients (chosen-provider wire I/O).
builder.Services.AddOmnisOpenAiUpstream();
builder.Services.AddOmnisAnthropicUpstream();
builder.Services.AddOmnisGeminiUpstream();
builder.Services.AddOmnisOpenRouterUpstream();

// Claude slot mapping: user-added providers, the slot-map snapshot, the rate-limit bench and the
// fallback walker (spec 2026-12-11).
builder.Services.AddOmnisSlotMapping();

// Router-side image fetch+inline for providers that can't dereference a remote image URL.
// SSRF-guarded: connect-time IP validation (blocks private/link-local + DNS-rebinding), no redirects.
builder.Services.AddHttpClient<IImageMaterializer, ImageMaterializer>()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        ConnectCallback = SafeImageFetch.ConnectAsync,
        AllowAutoRedirect = false,
    });

// BYOK credential resolution for the chosen provider.
builder.Services.AddScoped<IProviderCredentialResolver, ProviderCredentialResolver>();

var app = builder.Build();

// Self-host bootstrap: create/upgrade the schema on start (no manual migration step), and seed the
// first router token from config when the store has none (solves the auth chicken-and-egg).
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
    db.Database.Migrate();
    scope.ServiceProvider.GetRequiredService<SlotMapStore>().ReloadAsync(db, CancellationToken.None).GetAwaiter().GetResult();

    var bootstrapToken = app.Configuration["Omnis:BootstrapToken"];
    if (!string.IsNullOrWhiteSpace(bootstrapToken) && !db.RouterTokens.Any())
    {
        db.RouterTokens.Add(new RouterToken
        {
            Id = Guid.NewGuid().ToString("n"),
            TenantId = "default",
            HashedToken = RouterTokenHasher.Hash(bootstrapToken),
            Name = "bootstrap",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        db.SaveChanges();
    }
}

// Outermost first: the error boundary must wrap everything downstream of it, including auth.
app.UseOmnisErrorHandling();
app.UseRouterTokenAuth();

app.MapOmnisHealthEndpoints();
app.MapChatCompletions();
app.MapMessages();
app.MapCountTokens();
app.MapGeminiGenerate();
app.MapRoute();
app.MapModels();
app.MapAnalyticsDecisions();
app.MapCacheHygieneSummary();
app.MapCacheHygieneFixes();
app.MapKeys();
app.MapModelMapping();
app.MapUi();

app.Run();

// Test-visible partial so WebApplicationFactory<Program> can bootstrap the host in-process.
public partial class Program
{
}
