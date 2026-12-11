using System.Text.Json;
using System.Text.Json.Serialization;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping.Presets;

public sealed record PresetModel(string Id, decimal? InputUsdPerMTok, decimal? OutputUsdPerMTok);

public sealed record ProviderPreset(
    ProviderId Id,
    string DisplayName,
    ProviderKind Kind,
    string BaseUrl,
    AuthHeaderStyle Auth,
    string? KeyUrl,
    ModelCapabilities Capabilities,
    int FirstByteTimeoutSeconds,
    string? PricingDate,
    IReadOnlyList<PresetModel> Models);

/// <summary>The provider presets shipped inside the binary (embedded presets.json).</summary>
public static class PresetCatalog
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private static readonly Lazy<IReadOnlyList<ProviderPreset>> Loaded = new(Load);

    public static IReadOnlyList<ProviderPreset> All => Loaded.Value;

    public static ProviderPreset? Find(string id) =>
        All.FirstOrDefault(p => string.Equals(p.Id.Value, id, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ProviderPreset> Load()
    {
        using var stream = typeof(PresetCatalog).Assembly.GetManifestResourceStream("OmnisRouter.Presets.json")
            ?? throw new InvalidOperationException("Embedded presets.json is missing.");
        var file = JsonSerializer.Deserialize<PresetFile>(stream, Json)
            ?? throw new InvalidDataException("presets.json is empty.");

        return file.Presets.Select(p => new ProviderPreset(
            ProviderId.Parse(p.Id),
            p.DisplayName,
            Enum.Parse<ProviderKind>(p.Kind),
            p.BaseUrl,
            Enum.Parse<AuthHeaderStyle>(p.Auth),
            p.KeyUrl,
            p.Capabilities.Aggregate(ModelCapabilities.None, (acc, c) => acc | Enum.Parse<ModelCapabilities>(c)),
            p.FirstByteTimeoutSeconds,
            p.PricingDate,
            p.Models.Select(m => new PresetModel(m.Id, m.InputUsdPerMTok, m.OutputUsdPerMTok)).ToList())).ToList();
    }

    private sealed record PresetFile(IReadOnlyList<PresetDto> Presets);

    private sealed record PresetDto(
        string Id,
        string DisplayName,
        string Kind,
        string BaseUrl,
        string Auth,
        string? KeyUrl,
        IReadOnlyList<string> Capabilities,
        int FirstByteTimeoutSeconds,
        string? PricingDate,
        IReadOnlyList<ModelDto> Models);

    private sealed record ModelDto(
        string Id,
        [property: JsonPropertyName("input_usd_per_mtok")] decimal? InputUsdPerMTok,
        [property: JsonPropertyName("output_usd_per_mtok")] decimal? OutputUsdPerMTok);
}
