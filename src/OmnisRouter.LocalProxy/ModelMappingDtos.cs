using System.Text.Json.Serialization;

namespace OmnisRouter.LocalProxy;

public sealed record PresetInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("base_url")] string BaseUrl,
    [property: JsonPropertyName("auth")] string Auth,
    [property: JsonPropertyName("key_url")] string? KeyUrl);

public sealed record ProviderModelInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("input_usd_per_mtok")] decimal? InputUsdPerMTok,
    [property: JsonPropertyName("output_usd_per_mtok")] decimal? OutputUsdPerMTok,
    [property: JsonPropertyName("source")] string Source)
{
    /// <summary>"free", "local", "$0.11 / $0.34 per M" or "unpriced", for pickers.</summary>
    public string PriceTag(bool local) =>
        InputUsdPerMTok is null || OutputUsdPerMTok is null ? "unpriced"
        : InputUsdPerMTok == 0m && OutputUsdPerMTok == 0m ? (local ? "local" : "free")
        : $"${InputUsdPerMTok:0.###} / ${OutputUsdPerMTok:0.###} per M";
}

public sealed record ProviderInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("built_in")] bool BuiltIn,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("base_url")] string? BaseUrl,
    [property: JsonPropertyName("auth")] string? Auth,
    [property: JsonPropertyName("has_key")] bool HasKey,
    [property: JsonPropertyName("models")] IReadOnlyList<ProviderModelInfo> Models)
{
    public bool IsLocal => Auth == "none";
}

public sealed record ProviderTestResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("latency_ms")] int LatencyMs,
    [property: JsonPropertyName("error")] string? Error);
