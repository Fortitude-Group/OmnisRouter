using OmnisRouter.Core.Model;

namespace OmnisRouter.Store.Entities;

/// <summary>
/// A model offered by a user-added provider. Prices are USD per million tokens. Null means unpriced:
/// never guessed. Source is "preset", "discovered" or "manual".
/// </summary>
public sealed class ProviderModelRow
{
    public required string TenantId { get; set; }
    public required ProviderId ProviderId { get; set; }
    public required string ModelId { get; set; }
    public decimal? InputUsdPerMTok { get; set; }
    public decimal? OutputUsdPerMTok { get; set; }
    public ModelCapabilities? Capabilities { get; set; }
    public required string Source { get; set; }
}
