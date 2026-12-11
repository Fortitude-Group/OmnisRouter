namespace OmnisRouter.Upstream.Providers;

internal static class EndpointUri
{
    /// <summary>The base URL as a <see cref="Uri"/> with a trailing slash, so relative paths append rather than replace the last segment.</summary>
    public static Uri Base(string baseUrl) =>
        new(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/");
}
