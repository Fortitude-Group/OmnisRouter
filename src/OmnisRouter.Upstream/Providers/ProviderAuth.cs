using System.Net.Http.Headers;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

internal static class ProviderAuth
{
    public static void Apply(HttpRequestMessage request, AuthHeaderStyle style, string apiKey)
    {
        if (string.IsNullOrEmpty(apiKey))
        {
            return;
        }

        switch (style)
        {
            case AuthHeaderStyle.Bearer:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                break;
            case AuthHeaderStyle.XApiKey:
                request.Headers.Add("x-api-key", apiKey);
                break;
            case AuthHeaderStyle.None:
                break;
        }
    }
}
