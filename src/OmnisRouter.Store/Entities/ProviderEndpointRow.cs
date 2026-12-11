using OmnisRouter.Core.Model;

namespace OmnisRouter.Store.Entities;

/// <summary>A user-added provider endpoint. Built-ins are never stored here.</summary>
public sealed class ProviderEndpointRow
{
    public required string TenantId { get; set; }
    public required ProviderId Id { get; set; }
    public ProviderKind Kind { get; set; }
    public required string DisplayName { get; set; }
    public required string BaseUrl { get; set; }
    public string? PresetId { get; set; }
    public AuthHeaderStyle Auth { get; set; }
    public ModelCapabilities Capabilities { get; set; }
    public int FirstByteTimeoutSeconds { get; set; } = 30;
    public DateTimeOffset CreatedAt { get; set; }

    public ProviderEndpoint ToEndpoint() => new(Id, Kind, BaseUrl, Auth)
    {
        DisplayName = DisplayName,
        Capabilities = Capabilities,
        FirstByteTimeout = TimeSpan.FromSeconds(FirstByteTimeoutSeconds),
    };
}
