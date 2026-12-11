using System.Net.Http.Json;
using System.Text.Json;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

public interface IModelDiscovery
{
    Task<IReadOnlyList<string>> ListModelIdsAsync(ProviderEndpoint endpoint, string apiKey, CancellationToken ct);
}

/// <summary>Reads an endpoint's model list: GET {base}models (OpenAI) or {base}v1/models (Anthropic).</summary>
public sealed class ModelDiscovery(HttpClient http, TimeSpan? timeout = null) : IModelDiscovery
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(15);

    public async Task<IReadOnlyList<string>> ListModelIdsAsync(ProviderEndpoint endpoint, string apiKey, CancellationToken ct)
    {
        var path = endpoint.Kind == ProviderKind.AnthropicCompatible ? "v1/models" : "models";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(EndpointUri.Base(endpoint.BaseUrl), path));
        if (endpoint.Kind == ProviderKind.AnthropicCompatible)
        {
            request.Headers.Add("anthropic-version", "2023-06-01");
        }

        ProviderAuth.Apply(request, endpoint.Auth, apiKey);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        try
        {
            using var response = await http.SendAsync(request, limit.Token).ConfigureAwait(false);
            UpstreamResponse.EnsureSuccess(response);

            using var doc = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false), cancellationToken: limit.Token).ConfigureAwait(false);
            return ReadIds(doc);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new TimeoutException("Model list didn't arrive within 15s.");
        }
    }

    private static IReadOnlyList<string> ReadIds(JsonDocument doc)
    {
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return data.EnumerateArray()
            .Select(m => m.TryGetProperty("id", out var id) ? id.GetString() : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }
}
