using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Tests;

public class ProviderIdTests
{
    [Theory]
    [InlineData("groq")]
    [InlineData("my-vllm")]
    [InlineData("OLLAMA")]
    [InlineData("a1")]
    public void Valid_slugs_parse_and_lower_case(string raw)
    {
        Assert.True(ProviderId.TryParse(raw, out var id));
        Assert.Equal(raw.ToLowerInvariant(), id.Value);
        Assert.Equal(raw.ToLowerInvariant(), id.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-groq")]
    [InlineData("groq/x")]
    [InlineData("has space")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")] // 33 chars
    [InlineData(null)]
    public void Invalid_slugs_are_rejected(string? raw)
    {
        Assert.False(ProviderId.TryParse(raw, out _));
    }

    [Fact]
    public void Built_ins_have_fixed_ids()
    {
        Assert.Equal("anthropic", ProviderId.Anthropic.Value);
        Assert.Equal("openai", ProviderId.OpenAI.Value);
        Assert.Equal("gemini", ProviderId.Gemini.Value);
        Assert.Equal("openrouter", ProviderId.OpenRouter.Value);
        Assert.True(ProviderId.Parse("Anthropic").IsBuiltIn);
        Assert.False(ProviderId.Parse("groq").IsBuiltIn);
    }

    [Fact]
    public void Equality_is_by_value()
    {
        Assert.Equal(ProviderId.Parse("groq"), ProviderId.Parse("GROQ"));
        Assert.Equal(new ModelRef(ProviderId.Anthropic, "m"), new ModelRef(ProviderId.Parse("anthropic"), "m"));
    }

    [Fact]
    public void ModelRef_keeps_lowercase_pricing_key_and_string_form()
    {
        var m = new ModelRef(ProviderId.Anthropic, "claude-haiku-4-5");
        Assert.Equal("anthropic/claude-haiku-4-5", m.PricingKey);
        Assert.Equal("anthropic/claude-haiku-4-5", m.ToString());
    }
}
