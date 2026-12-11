using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>Anthropic Messages over HTTP for any endpoint that speaks it. Auth is the caller's.</summary>
internal static class AnthropicWireTransport
{
    public static async Task<ChatResponse> SendAsync(
        HttpClient http, ChatRequest request, ModelRef model, string anthropicVersion,
        Action<HttpRequestMessage> authorize, CancellationToken ct)
    {
        var wire = AnthropicRequestMapper.ToWireRequest(request, model, stream: false);
        using var message = Create(wire, anthropicVersion, authorize);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        var body = await response.Content
            .ReadFromJsonAsync<AnthropicMessagesResponse>(AnthropicUpstreamClient.JsonOptions, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Upstream response body was empty or invalid JSON.");
        return AnthropicResponseMapper.ToChatResponse(body, model);
    }

    public static async IAsyncEnumerable<NeutralStreamEvent> StreamAsync(
        HttpClient http, ChatRequest request, ModelRef model, string anthropicVersion,
        Action<HttpRequestMessage> authorize, [EnumeratorCancellation] CancellationToken ct)
    {
        var wire = AnthropicRequestMapper.ToWireRequest(request, model, stream: true);
        using var message = Create(wire, anthropicVersion, authorize);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        yield return new StreamMessageStart(model);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var parser = SseParser.Create(stream);
        var state = new AnthropicStreamState();

        await foreach (var item in parser.EnumerateAsync(ct).ConfigureAwait(false))
        {
            if (string.IsNullOrEmpty(item.EventType) || string.IsNullOrEmpty(item.Data))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(item.Data);
            foreach (var e in state.Process(item.EventType, doc.RootElement))
            {
                yield return e;
            }
        }
    }

    private static HttpRequestMessage Create(AnthropicMessagesRequest body, string anthropicVersion, Action<HttpRequestMessage> authorize)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "v1/messages")
        {
            Content = JsonContent.Create(body, options: AnthropicUpstreamClient.JsonOptions),
        };
        message.Headers.Add("anthropic-version", anthropicVersion);
        authorize(message);
        return message;
    }
}
