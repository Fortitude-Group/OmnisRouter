using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Routing.Tests.Mapping;

public class MappedRequestShaperTests
{
    private static readonly ProviderId DeepSeek = ProviderId.Parse("deepseek");

    private static ChatRequest WithThinking() => new()
    {
        Model = "claude-opus-5-5",
        Thinking = new ThinkingConfig { Enabled = true, BudgetTokens = 4000 },
        CapabilitiesUsed = RequestCapabilities.Thinking | RequestCapabilities.ThinkingWithSignature | RequestCapabilities.NumericReasoningBudget,
        OriginFormat = ClientFormat.Anthropic,
        Messages =
        [
            new Message(Role.User, [new TextPart("q")]),
            new Message(Role.Assistant,
            [
                new ThinkingPart { Text = "a", Signature = "sig-anthropic", OriginProvider = ProviderId.Anthropic },
                new ThinkingPart { Text = "d", Signature = "sig-deepseek", OriginProvider = DeepSeek },
                new TextPart("answer"),
            ]),
            new Message(Role.User, [new TextPart("next")]),
        ],
    };

    [Fact]
    public void Anthropic_target_keeps_only_anthropic_thinking()
    {
        var target = new ModelRef(ProviderId.Anthropic, "claude-opus-5-5") { Capabilities = ModelCapabilities.Thinking | ModelCapabilities.Streaming };
        var shaped = MappedRequestShaper.Shape(WithThinking(), target);
        var thinking = shaped.Messages[1].Parts.OfType<ThinkingPart>().ToList();
        Assert.Equal("sig-anthropic", Assert.Single(thinking).Signature);
        Assert.NotNull(shaped.Thinking);
        Assert.True(shaped.CapabilitiesUsed.HasFlag(RequestCapabilities.ThinkingWithSignature));
    }

    [Fact]
    public void Same_provider_target_keeps_its_own_thinking()
    {
        var target = new ModelRef(DeepSeek, "deepseek-v4") { Capabilities = ModelCapabilities.Thinking | ModelCapabilities.Streaming };
        var shaped = MappedRequestShaper.Shape(WithThinking(), target);
        Assert.Equal("sig-deepseek", Assert.Single(shaped.Messages[1].Parts.OfType<ThinkingPart>()).Signature);
    }

    [Fact]
    public void Target_without_thinking_drops_all_thinking_and_the_config()
    {
        var target = new ModelRef(ProviderId.Parse("groq"), "llama") { Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools };
        var shaped = MappedRequestShaper.Shape(WithThinking(), target);
        Assert.Empty(shaped.Messages[1].Parts.OfType<ThinkingPart>());
        Assert.Single(shaped.Messages[1].Parts.OfType<TextPart>());
        Assert.Null(shaped.Thinking);
        Assert.Equal(RequestCapabilities.None, shaped.CapabilitiesUsed & (RequestCapabilities.Thinking | RequestCapabilities.ThinkingWithSignature | RequestCapabilities.NumericReasoningBudget));
    }

    [Fact]
    public void Request_without_thinking_is_returned_unchanged()
    {
        var plain = new ChatRequest { Messages = [new Message(Role.User, [new TextPart("q")])], OriginFormat = ClientFormat.Anthropic };
        Assert.Same(plain, MappedRequestShaper.Shape(plain, new ModelRef(ProviderId.Parse("groq"), "x")));
    }

    private static ChatRequest ThinkingOnlyTurn() => new()
    {
        OriginFormat = ClientFormat.Anthropic,
        CapabilitiesUsed = RequestCapabilities.Thinking | RequestCapabilities.ThinkingWithSignature,
        Messages =
        [
            new Message(Role.User, [new TextPart("q")]),
            new Message(Role.Assistant, [new ThinkingPart { Text = "d", Signature = "sig-deepseek", OriginProvider = DeepSeek }]),
            new Message(Role.User, [new TextPart("next")]),
        ],
    };

    [Fact]
    public void A_turn_that_was_only_foreign_thinking_is_dropped_not_kept_whole()
    {
        var target = new ModelRef(ProviderId.Anthropic, "claude-opus-5-5") { Capabilities = ModelCapabilities.Thinking };
        var shaped = MappedRequestShaper.Shape(ThinkingOnlyTurn(), target);
        Assert.Equal(2, shaped.Messages.Count);
        Assert.Empty(shaped.Messages.SelectMany(m => m.Parts).OfType<ThinkingPart>());
    }

    [Fact]
    public void StripForeignThinking_keeps_the_targets_own_and_unattributed_thinking()
    {
        var request = WithThinking() with
        {
            Messages =
            [
                .. WithThinking().Messages,
                new Message(Role.Assistant, [new ThinkingPart { Text = "x", Signature = "s" }, new TextPart("y")]),
            ],
        };
        var stripped = MappedRequestShaper.StripForeignThinking(request, ProviderId.Anthropic);
        Assert.Equal("sig-anthropic", Assert.Single(stripped.Messages[1].Parts.OfType<ThinkingPart>()).Signature);
        Assert.Single(stripped.Messages[3].Parts.OfType<ThinkingPart>());
        Assert.NotNull(stripped.Thinking);
        Assert.Equal(request.CapabilitiesUsed, stripped.CapabilitiesUsed);
    }

    [Fact]
    public void StripForeignThinking_leaves_a_request_with_nothing_foreign_untouched()
    {
        var request = ThinkingOnlyTurn();
        Assert.Same(request, MappedRequestShaper.StripForeignThinking(request, DeepSeek));
    }

    [Fact]
    public void StripForeignThinking_drops_a_turn_that_was_only_foreign_thinking_and_clears_the_signature_flag()
    {
        var stripped = MappedRequestShaper.StripForeignThinking(ThinkingOnlyTurn(), ProviderId.Anthropic);
        Assert.Equal(2, stripped.Messages.Count);
        Assert.False(stripped.CapabilitiesUsed.HasFlag(RequestCapabilities.ThinkingWithSignature));
        Assert.True(stripped.CapabilitiesUsed.HasFlag(RequestCapabilities.Thinking));
    }
}
