using System.Net.Http.Json;
using System.Text.Json;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

public interface IModelDiscovery
{
    Task<IReadOnlyList<string>> ListModelIdsAsync(ProviderEndpoint endpoint, string apiKey, CancellationToken ct);
}

/// <summary>Reads an endpoint's model list: GET {base}models (OpenAI) or {base}v1/models (Anthropic).</summary>
public sealed class ModelDiscovery(HttpClient http) : IModelDiscovery
{
    public async Task<IReadOnlyList<string>> ListModelIdsAsync(ProviderEndpoint endpoint, string apiKey, CancellationToken ct)
    {
        var path = endpoint.Kind == ProviderKind.AnthropicCompatible ? "v1/models" : "models";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(endpoint.BaseUrl), path));
        if (endpoint.Kind == ProviderKind.AnthropicCompatible)
        {
            request.Headers.Add("anthropic-version", "2023-06-01");
        }

        ProviderAuth.Apply(request, endpoint.Auth, apiKey);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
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
