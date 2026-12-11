using OmnisRouter.Api.Cli;

namespace OmnisRouter.Api.Tests;

public class ModelsCliTests
{
    [Fact]
    public async Task Missing_token_is_a_clear_error()
    {
        var error = new StringWriter();
        var code = await ModelsCommand.RunAsync(["map", "show"], new StringWriter(), error, _ => null);
        Assert.Equal(1, code);
        Assert.Contains("OMNISROUTER_TOKEN", error.ToString());
    }

    [Fact]
    public void Recognises_its_commands_only()
    {
        Assert.True(ModelsCommand.Handles(["provider", "list"]));
        Assert.True(ModelsCommand.Handles(["map", "show"]));
        Assert.True(ModelsCommand.Handles(["claude"]));
        Assert.False(ModelsCommand.Handles(["collect"]));
        Assert.False(ModelsCommand.Handles([]));
    }

    [Fact]
    public async Task Unknown_subcommand_prints_usage()
    {
        var error = new StringWriter();
        var code = await ModelsCommand.RunAsync(["provider", "frobnicate", "--token", "t"], new StringWriter(), error, _ => null);
        Assert.Equal(1, code);
        Assert.Contains("omnisrouter provider list", error.ToString());
    }

    [Fact]
    public async Task A_bad_slot_name_is_rejected_before_any_request()
    {
        var error = new StringWriter();
        var code = await ModelsCommand.RunAsync(["map", "gpt", "a/b", "--token", "t", "--url", "http://127.0.0.1:1"], new StringWriter(), error, _ => null);
        Assert.Equal(1, code);
        Assert.Contains("fable, opus, sonnet or haiku", error.ToString());
    }

    [Fact]
    public async Task An_unreachable_router_is_reported_without_the_key()
    {
        var error = new StringWriter();
        var code = await ModelsCommand.RunAsync(
            ["provider", "add", "groq", "--key", "gsk-secret", "--token", "t", "--url", "http://127.0.0.1:1"],
            new StringWriter(), error, _ => null);
        Assert.Equal(1, code);
        Assert.Contains("Couldn't reach the router", error.ToString());
        Assert.DoesNotContain("gsk-secret", error.ToString());
    }

    [Fact]
    public void Claude_args_drop_url_and_token_with_their_values()
    {
        var kept = ModelsCommand.ClaudeArguments(["claude", "--url", "http://x", "-p", "hi", "--token", "secret", "--model", "opus"]);
        Assert.Equal(["-p", "hi", "--model", "opus"], kept);
    }
}
