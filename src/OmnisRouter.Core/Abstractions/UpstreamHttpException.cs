using System.Net;

namespace OmnisRouter.Core.Abstractions;

/// <summary>
/// A non-success upstream HTTP status, with the provider's Retry-After when it sent one. Content-free:
/// the message never includes the response body.
/// </summary>
public sealed class UpstreamHttpException(HttpStatusCode status, TimeSpan? retryAfter)
    : HttpRequestException($"Upstream returned {(int)status} ({status}).", inner: null, statusCode: status)
{
    public HttpStatusCode Status { get; } = status;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}
