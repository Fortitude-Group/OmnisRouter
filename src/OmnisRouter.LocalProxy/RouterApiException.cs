using System.Net;
using System.Text.Json;

namespace OmnisRouter.LocalProxy;

/// <summary>
/// The router answered with a non-2xx status. Carries the HTTP status and the server's
/// <c>{"error":{"code","message"}}</c> fields; when the body isn't that shape, <see cref="Code"/> is the
/// raw status number and <see cref="ServerMessage"/> is the body (or the reason phrase if empty).
/// </summary>
public sealed class RouterApiException : HttpRequestException
{
    public RouterApiException(int status, string code, string serverMessage)
        : base($"Router returned {status}: {code}: {serverMessage}", null, (HttpStatusCode)status)
    {
        Status = status;
        Code = code;
        ServerMessage = serverMessage;
    }

    public int Status { get; }

    public string Code { get; }

    /// <summary>The server's message (not named Message, which holds the combined text).</summary>
    public string ServerMessage { get; }

    public static RouterApiException From(HttpStatusCode status, string body)
    {
        var raw = ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                && error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
            {
                return new RouterApiException((int)status, code.GetString()!, message.GetString()!);
            }
        }
        catch (JsonException)
        {
        }

        var text = string.IsNullOrWhiteSpace(body) ? status.ToString() : body.Trim();
        return new RouterApiException((int)status, raw, text.Length > 300 ? text[..300] : text);
    }
}
