using System.Text.Json;
using OmnisRouter.Adapters.Anthropic;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;

namespace OmnisRouter.Adapters.Tests;

public class ThinkingProvenanceTests
{
    private static readonly ProviderId DeepSeek = ProviderId.Parse("deepseek");

    private static ModelDecision Decision(ProviderId provider) =>
        new() { Chosen = new ModelRef(provider, "m"), PolicyVersion = "t" };

    private static async IAsyncEnumerable<NeutralStreamEvent> Async(IEnumerable<NeutralStreamEvent> items)
    {
        foreach (var item in items)
        {
            yield return item;
            await Task.Yield();
        }
    }

    [Fact]
    public void Wrap_and_unwrap_round_trip()
    {
        var raw = ThinkingSignatureTag.Wrap(DeepSeek, "abc.def");
        Assert.Equal("omnis1.deepseek.abc.def", raw);
        Assert.True(ThinkingSignatureTag.TryUnwrap(raw, out var origin, out var sig));
        Assert.Equal(DeepSeek, origin);
        Assert.Equal("abc.def", sig);

        Assert.True(ThinkingSignatureTag.TryUnwrap(ThinkingSignatureTag.Wrap(DeepSeek, null), out _, out var empty));
        Assert.Null(empty);
        Assert.False(ThinkingSignatureTag.TryUnwrap("EqQBCkgIAxABGAIiQL", out _, out _));
    }

    [Fact]
    public void Ingress_records_the_origin_from_the_tag()
    {
        var body = JsonDocument.Parse("""
            {"model":"claude-opus-5-5","max_tokens":10,"messages":[
              {"role":"user","content":"hi"},
              {"role":"assistant","content":[
                {"type":"thinking","thinking":"t1","signature":"omnis1.deepseek.xyz"},
                {"type":"thinking","thinking":"t2","signature":"realanthropicsig"},
                {"type":"text","text":"ok"}]},
              {"role":"user","content":"go"}]}
            """).RootElement;

        var request = new AnthropicAdapter().ToInternal(body);
        var thinking = request.Messages[1].Parts.OfType<ThinkingPart>().ToList();

        Assert.Equal(DeepSeek, thinking[0].OriginProvider);
        Assert.Equal("xyz", thinking[0].Signature);
        Assert.Equal(ProviderId.Anthropic, thinking[1].OriginProvider);
        Assert.Equal("realanthropicsig", thinking[1].Signature);
    }

    [Fact]
    public void Non_streaming_egress_wraps_only_foreign_thinking()
    {
        var response = new ChatResponse { Content = [new ThinkingPart { Text = "hm", Signature = null }] };
        var adapter = new AnthropicAdapter();

        var foreign = adapter.ToClientResponse(response, Decision(DeepSeek));
        Assert.Equal("omnis1.deepseek.", foreign.GetProperty("content")[0].GetProperty("signature").GetString());

        var anthropic = adapter.ToClientResponse(response with { Content = [new ThinkingPart { Text = "hm", Signature = "s" }] }, Decision(ProviderId.Anthropic));
        Assert.Equal("s", anthropic.GetProperty("content")[0].GetProperty("signature").GetString());
    }

    [Fact]
    public async Task Streaming_egress_tags_foreign_thinking_blocks()
    {
        var events = new NeutralStreamEvent[]
        {
            new StreamMessageStart(new ModelRef(DeepSeek, "m")),
            new StreamBlockStart(0, "thinking"),
            new StreamThinkingDelta(0, Text: "hm"),
            new StreamBlockStop(0),
            new StreamBlockStart(1, "thinking"),
            new StreamThinkingDelta(1, Signature: "abc"),
            new StreamThinkingDelta(1, Signature: "def"),
            new StreamBlockStop(1),
            new StreamMessageStop(StopReason.EndTurn, new Usage()),
        };

        var signatures = new Dictionary<int, string>();
        await foreach (var item in AnthropicStream.ToClientStream(Async(events), Decision(DeepSeek), default))
        {
            using var doc = JsonDocument.Parse(item.Data);
            if (doc.RootElement.TryGetProperty("delta", out var delta)
                && delta.TryGetProperty("type", out var type) && type.GetString() == "signature_delta")
            {
                var index = doc.RootElement.GetProperty("index").GetInt32();
                signatures[index] = signatures.GetValueOrDefault(index, "") + delta.GetProperty("signature").GetString();
            }
        }

        Assert.Equal("omnis1.deepseek.", signatures[0]);
        Assert.Equal("omnis1.deepseek.abcdef", signatures[1]);
    }

    [Fact]
    public async Task Streaming_egress_leaves_anthropic_thinking_alone()
    {
        var events = new NeutralStreamEvent[]
        {
            new StreamBlockStart(0, "thinking"),
            new StreamThinkingDelta(0, Signature: "abc"),
            new StreamBlockStop(0),
        };

        var signatures = new List<string>();
        await foreach (var item in AnthropicStream.ToClientStream(Async(events), Decision(ProviderId.Anthropic), default))
        {
            using var doc = JsonDocument.Parse(item.Data);
            if (doc.RootElement.TryGetProperty("delta", out var delta)
                && delta.TryGetProperty("type", out var type) && type.GetString() == "signature_delta")
            {
                signatures.Add(delta.GetProperty("signature").GetString()!);
            }
        }

        Assert.Equal(["abc"], signatures);
    }
}
