using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping.Presets;

namespace OmnisRouter.Routing.Tests;

public class PresetCatalogTests
{
    [Fact]
    public void Ships_the_agreed_presets()
    {
        var ids = PresetCatalog.All.Select(p => p.Id.Value).ToHashSet();
        foreach (var expected in new[] { "nim", "groq", "cerebras", "deepseek", "kimi", "zai", "mistral", "together", "fireworks", "ollama", "lmstudio" })
        {
            Assert.Contains(expected, ids);
        }
    }

    [Fact]
    public void Every_preset_is_well_formed()
    {
        Assert.Equal(PresetCatalog.All.Count, PresetCatalog.All.Select(p => p.Id).Distinct().Count());
        foreach (var p in PresetCatalog.All)
        {
            Assert.False(p.Id.IsBuiltIn, $"{p.Id} clashes with a built-in");
            Assert.True(p.Kind is ProviderKind.OpenAiCompatible or ProviderKind.AnthropicCompatible, $"{p.Id} kind");
            Assert.True(Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var uri), $"{p.Id} base url");
            Assert.EndsWith("/", p.BaseUrl);
            var local = uri!.Host is "127.0.0.1" or "localhost";
            Assert.Equal(local ? "http" : "https", uri.Scheme);
            Assert.Equal(local, p.Auth == AuthHeaderStyle.None);
            Assert.True(p.Capabilities.HasFlag(ModelCapabilities.Streaming), $"{p.Id} streaming");
            Assert.InRange(p.FirstByteTimeoutSeconds, 5, 600);
            Assert.Equal(p.Models.Count, p.Models.Select(m => m.Id).Distinct().Count());
            foreach (var m in p.Models)
            {
                Assert.True(m.InputUsdPerMTok is null or >= 0m && m.OutputUsdPerMTok is null or >= 0m, $"{p.Id}/{m.Id} price");
            }

            var anyPrice = p.Models.Any(m => m.InputUsdPerMTok is not null || m.OutputUsdPerMTok is not null);
            Assert.True(!anyPrice || local || p.PricingDate is not null, $"{p.Id} has prices but no pricing_date");
        }
    }

    [Fact]
    public void Find_is_case_insensitive()
    {
        Assert.NotNull(PresetCatalog.Find("GROQ"));
        Assert.Null(PresetCatalog.Find("nope"));
    }
}
