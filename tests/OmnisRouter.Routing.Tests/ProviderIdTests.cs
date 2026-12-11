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

    [Fact]
    public void Sorts_built_ins_in_enum_order_then_others_by_value()
    {
        ProviderId[] ids =
        [
            ProviderId.Parse("groq"), ProviderId.OpenRouter, ProviderId.Anthropic,
            ProviderId.Gemini, ProviderId.OpenAI, ProviderId.Parse("cerebras"),
        ];

        var sorted = ids.OrderBy(x => x).Select(x => x.Value).ToArray();

        Assert.Equal(["anthropic", "openai", "gemini", "openrouter", "cerebras", "groq"], sorted);
    }

    [Fact]
    public void CompareTo_itself_is_zero_and_default_sorts_first()
    {
        Assert.Equal(0, ProviderId.Parse("groq").CompareTo(ProviderId.Parse("groq")));
        Assert.True(default(ProviderId).CompareTo(ProviderId.Anthropic) < 0);
    }

    [Fact]
    public void Linq_tie_break_by_provider_does_not_throw()
    {
        var items = new[]
        {
            (Cost: 1m, Provider: ProviderId.OpenAI),
            (Cost: 1m, Provider: ProviderId.Anthropic),
        };

        var first = items.OrderBy(x => x.Cost).ThenBy(x => x.Provider).First();

        Assert.Equal(ProviderId.Anthropic, first.Provider);
    }
}
