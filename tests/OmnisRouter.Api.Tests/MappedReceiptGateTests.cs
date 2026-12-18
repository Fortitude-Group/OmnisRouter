using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;
using OmnisRouter.Vigil;

namespace OmnisRouter.Api.Tests;

public class MappedReceiptGateTests
{
    private static DecisionLogEntry Mapped() => new()
    {
        RequestHash = "h", ChosenProvider = ProviderId.Parse("groq"), ChosenModelId = "m", PolicyVersion = "slotmap-v1",
        Reason = RoutingReason.SlotMapped, Selection = "mapped", RequestedModel = "claude-haiku-4-5",
        MappedSavingUsd = 0.01m, FallbackTrail = "groq/m: answered", ActualCostUsd = 0.001m, ActualCostDeltaVsBigUsd = 0m,
    };

    [Fact]
    public void Mapped_receipts_stay_local_while_the_gate_is_off()
    {
        Assert.False(IngestRecordMapper.ShouldPush(Mapped(), emitMappedReceipts: false));
        Assert.True(IngestRecordMapper.ShouldPush(Mapped(), emitMappedReceipts: true));
        Assert.True(IngestRecordMapper.ShouldPush(Mapped() with { Selection = "scored" }, emitMappedReceipts: false));
        Assert.True(IngestRecordMapper.ShouldPush(Mapped() with { Selection = null }, emitMappedReceipts: false));
    }

    [Fact]
    public void Mapped_fields_appear_only_when_asked_for()
    {
        var off = IngestRecordMapper.ToRecord(Mapped(), "r");
        Assert.False(off.ContainsKey("selection"));

        var on = IngestRecordMapper.ToRecord(Mapped(), "r", emitMappedFields: true);
        Assert.Equal("mapped", on["selection"]!.GetValue<string>());
        Assert.Equal("claude-haiku-4-5", on["requested_model"]!.GetValue<string>());
        Assert.Equal(0.01, on["mapped_saving_usd"]!.GetValue<double>());
        Assert.Equal("slot_mapped", on["reason"]!.GetValue<string>());
        Assert.Equal(0.0, on["actual_cost_delta_vs_big_usd"]!.GetValue<double>());
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class OneClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static async Task<(CountingHandler Handler, VigilReceiptPusher Pusher)> SeededAsync(
        OmnisApiFactory factory, bool emitMapped, params DecisionLogEntry[] entries)
    {
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        using (var scope = scopes.CreateScope())
        {
            var log = scope.ServiceProvider.GetRequiredService<IDecisionLog>();
            foreach (var e in entries)
            {
                await log.AppendAsync(e, CancellationToken.None);
            }
        }

        var handler = new CountingHandler();
        var pusher = new VigilReceiptPusher(scopes, new OneClientFactory(handler),
            new OmnisVigilOptions
            {
                Enabled = true, Endpoint = "https://vigil.test", ProjectKey = "pk", BatchSize = 200,
                EmitMappedReceipts = emitMapped,
            },
            new RouterIdentity("r1"), NullLogger<VigilReceiptPusher>.Instance);
        return (handler, pusher);
    }

    [Fact]
    public void Mapped_receipts_are_emitted_by_default()
    {
        Assert.True(new OmnisVigilOptions().EmitMappedReceipts);
    }

    [Fact]
    public async Task Pusher_skips_mapped_rows_posts_nothing_and_still_advances_the_cursor()
    {
        using var factory = new OmnisApiFactory();
        var (handler, pusher) = await SeededAsync(factory, false, Mapped() with { Id = "m-1", TenantId = "default" });

        await pusher.DrainAsync(CancellationToken.None);
        Assert.Empty(handler.Bodies);

        // A scored row added afterwards is pushed alone: the mapped row was passed over, not retried.
        var scopes = factory.Services.GetRequiredService<IServiceScopeFactory>();
        using (var scope = scopes.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDecisionLog>().AppendAsync(
                Mapped() with { Id = "s-1", TenantId = "default", Selection = "scored", ChosenProvider = ProviderId.OpenAI },
                CancellationToken.None);
        }

        await pusher.DrainAsync(CancellationToken.None);
        var records = JsonSerializer.Deserialize<JsonElement>(Assert.Single(handler.Bodies)).GetProperty("records");
        Assert.Equal(1, records.GetArrayLength());
        Assert.Equal("s-1", records[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Pusher_sends_mapped_rows_with_their_fields_once_the_gate_is_on()
    {
        using var factory = new OmnisApiFactory();
        var (handler, pusher) = await SeededAsync(factory, true, Mapped() with { Id = "m-2", TenantId = "default" });

        await pusher.DrainAsync(CancellationToken.None);

        var record = JsonSerializer.Deserialize<JsonElement>(Assert.Single(handler.Bodies)).GetProperty("records")[0];
        Assert.Equal("mapped", record.GetProperty("selection").GetString());
    }
}
