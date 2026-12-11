using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>OpenAI Chat Completions over HTTP for any endpoint that speaks it. Auth is the caller's.</summary>
internal static class OpenAiWireTransport
{
    public static async Task<ChatResponse> SendAsync(
        HttpClient http, ChatRequest request, ModelRef model, Action<HttpRequestMessage> authorize, CancellationToken ct)
    {
        var wire = OpenAiRequestMapper.ToWireRequest(request, model, stream: false);
        using var message = Create(wire, authorize);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        var body = await response.Content
            .ReadFromJsonAsync<OpenAiChatCompletionResponse>(OpenAiUpstreamClient.JsonOptions, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Upstream response body was empty or invalid JSON.");
        return OpenAiResponseMapper.ToChatResponse(body, model);
    }

    public static async IAsyncEnumerable<NeutralStreamEvent> StreamAsync(
        HttpClient http, ChatRequest request, ModelRef model, Action<HttpRequestMessage> authorize,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var wire = OpenAiRequestMapper.ToWireRequest(request, model, stream: true);
        using var message = Create(wire, authorize);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        yield return new StreamMessageStart(model);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var parser = SseParser.Create(stream);
        var state = new OpenAiStreamState();

        await foreach (var item in parser.EnumerateAsync(ct).ConfigureAwait(false))
        {
            if (item.Data is "[DONE]")
            {
                break;
            }

            var chunk = JsonSerializer.Deserialize<OpenAiChatCompletionChunk>(item.Data, OpenAiUpstreamClient.JsonOptions);
            if (chunk is null)
            {
                continue;
            }

            foreach (var e in state.Process(chunk))
            {
                yield return e;
            }
        }

        foreach (var e in state.Finalize())
        {
            yield return e;
        }
    }

    private static HttpRequestMessage Create(OpenAiChatRequest body, Action<HttpRequestMessage> authorize)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = JsonContent.Create(body, options: OpenAiUpstreamClient.JsonOptions),
        };
        authorize(message);
        return message;
    }
}
