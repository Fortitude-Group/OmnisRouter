using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;

namespace OmnisRouter.Api.Tests;

public class SlotMappingStoreTests
{
    [Fact]
    public async Task Providers_models_and_slots_round_trip()
    {
        using var factory = new OmnisApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
        var groq = ProviderId.Parse("groq");

        db.ProviderEndpoints.Add(new ProviderEndpointRow
        {
            TenantId = "default", Id = groq, Kind = ProviderKind.OpenAiCompatible, DisplayName = "Groq",
            BaseUrl = "https://api.groq.com/openai/v1/", Auth = AuthHeaderStyle.Bearer, PresetId = "groq",
            Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools, FirstByteTimeoutSeconds = 30,
            CreatedAt = DateTimeOffset.UnixEpoch,
        });
        db.ProviderModels.Add(new ProviderModelRow
        {
            TenantId = "default", ProviderId = groq, ModelId = "llama-4-scout",
            InputUsdPerMTok = 0.11m, OutputUsdPerMTok = null, Source = "preset",
        });
        db.SlotMapEntries.Add(new SlotMapEntry { TenantId = "default", Slot = ClaudeSlot.Haiku, Position = 0, ProviderId = groq, ModelId = "llama-4-scout" });
        db.DecisionLogEntries.Add(new DecisionLogEntry
        {
            RequestHash = "h", ChosenProvider = groq, ChosenModelId = "llama-4-scout", PolicyVersion = "slotmap-v1",
            Selection = "mapped", RequestedModel = "claude-haiku-4-5", MappedSavingUsd = 0.0042m,
            FallbackTrail = "groq/llama-4-scout: answered",
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var row = await db.ProviderEndpoints.SingleAsync();
        Assert.Equal(groq, row.Id);
        Assert.Equal(ProviderKind.OpenAiCompatible, row.Kind);
        var model = await db.ProviderModels.SingleAsync();
        Assert.Equal(0.11m, model.InputUsdPerMTok);
        Assert.Null(model.OutputUsdPerMTok);
        var slot = await db.SlotMapEntries.SingleAsync();
        Assert.Equal(ClaudeSlot.Haiku, slot.Slot);
        var entry = await db.DecisionLogEntries.SingleAsync();
        Assert.Equal("mapped", entry.Selection);
        Assert.Equal(0.0042m, entry.MappedSavingUsd);
    }
}
