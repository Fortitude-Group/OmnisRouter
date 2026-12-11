using OmnisRouter.Core.Abstractions;

namespace OmnisRouter.Upstream.Providers;

internal static class UpstreamResponse
{
    /// <summary>Throws <see cref="UpstreamHttpException"/> (with Retry-After) on a non-success status.</summary>
    public static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        TimeSpan? retryAfter = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => null,
        };

        if (retryAfter < TimeSpan.Zero)
        {
            retryAfter = TimeSpan.Zero;
        }

        throw new UpstreamHttpException(response.StatusCode, retryAfter);
    }
}
