namespace OmnisRouter.Core.Model;

/// <summary>How a provider expects its API key on the wire.</summary>
public enum AuthHeaderStyle
{
    XApiKey,
    Bearer,
    None,
}

/// <summary>A user-added provider endpoint (never a built-in), as the request path needs it.</summary>
public sealed record ProviderEndpoint(ProviderId Id, ProviderKind Kind, string BaseUrl, AuthHeaderStyle Auth)
{
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>Default capabilities for this endpoint's models (a model row can override).</summary>
    public ModelCapabilities Capabilities { get; init; } = ModelCapabilities.Streaming | ModelCapabilities.Tools;

    /// <summary>How long to wait for response headers before falling back to the next model.</summary>
    public TimeSpan FirstByteTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
