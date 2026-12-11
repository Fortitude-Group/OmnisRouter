using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Routing.Tests.Mapping;

public class SlotParserTests
{
    [Theory]
    [InlineData("claude-opus-5-5", ClaudeSlot.Opus)]
    [InlineData("claude-opus-5-5[1m]", ClaudeSlot.Opus)]
    [InlineData("CLAUDE-SONNET-5-5", ClaudeSlot.Sonnet)]
    [InlineData("claude-haiku-4-5-20251001", ClaudeSlot.Haiku)]
    [InlineData("claude-3-5-haiku-20241022", ClaudeSlot.Haiku)]
    [InlineData("claude-fable-5-2", ClaudeSlot.Fable)]
    [InlineData("opus", ClaudeSlot.Opus)]
    public void Recognises_claude_families(string model, ClaudeSlot expected)
    {
        Assert.True(SlotParser.TryParse(model, out var slot));
        Assert.Equal(expected, slot);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gpt-5")]
    [InlineData("auto")]
    [InlineData("my-opus-finetune")]
    [InlineData("claude-instant")]
    public void Ignores_everything_else(string? model)
    {
        Assert.False(SlotParser.TryParse(model, out _));
    }

    [Theory]
    [InlineData("claude-opus-5-5[1m]", "claude-opus-5-5")]
    [InlineData("claude-haiku-4-5-20251001", "claude-haiku-4-5")]
    [InlineData("claude-sonnet-5-5", "claude-sonnet-5-5")]
    public void Base_model_id_strips_context_and_date_suffixes(string model, string expected)
    {
        Assert.Equal(expected, SlotParser.BaseModelId(model));
    }
}
