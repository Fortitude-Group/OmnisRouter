using System.Text.Json;

namespace OmnisRouter.Api.Endpoints;

/// <summary>
/// <c>POST /v1/messages/count_tokens</c>. A local estimate (about four characters a token over the
/// whole body), because a mapped model can't count Anthropic tokens and Claude Code only uses the
/// figure to judge context size.
/// </summary>
public static class CountTokensEndpoint
{
    public static IEndpointRouteBuilder MapCountTokens(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/messages/count_tokens", async (HttpContext http, CancellationToken ct) =>
        {
            JsonElement body;
            try
            {
                body = await http.Request.ReadFromJsonAsync<JsonElement>(ct);
            }
            catch (JsonException)
            {
                throw new OmnisException(400, "invalid_request", "Request body is not valid JSON.");
            }

            var chars = body.GetRawText().Length;
            return Results.Ok(new { input_tokens = Math.Max(1, (int)Math.Ceiling(chars / 4.0)) });
        });
        return app;
    }
}
