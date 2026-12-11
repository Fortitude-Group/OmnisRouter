using OmnisRouter.Core.Model;

namespace OmnisRouter.Store.Entities;

/// <summary>One link in a slot's fallback chain. Position 0 is tried first.</summary>
public sealed class SlotMapEntry
{
    public required string TenantId { get; set; }
    public ClaudeSlot Slot { get; set; }
    public int Position { get; set; }
    public required ProviderId ProviderId { get; set; }
    public required string ModelId { get; set; }
}
