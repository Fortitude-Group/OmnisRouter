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

    [Fact]
    public void Claude_launch_tries_the_native_exe_before_the_npm_shim_on_windows()
    {
        Assert.Equal(["claude", "claude.cmd"], ModelsCommand.ClaudeExecutables(isWindows: true));
        Assert.Equal(["claude"], ModelsCommand.ClaudeExecutables(isWindows: false));
    }
}

public class ModelsCliKeyAndErrorTests
{
    private sealed class Stub(string json, System.Net.HttpStatusCode status) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    private const string Provider = """{"id":"groq","built_in":false,"kind":"openai_compatible","display_name":"Groq","base_url":"https://x/","auth":"bearer","has_key":false,"models":[]}""";
    private const string Created = """{"id":"k1","provider":"groq","label":"l","created_at":"2026-01-01T00:00:00Z","last_used_at":null}""";

    private static async Task<(int Code, string Out, string Err, Stub Stub)> Run(string[] args, Stub stub, string? stdin = null, Func<string, string?>? env = null)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await ModelsCommand.RunAsync(args, o, e, env ?? (_ => null), new StringReader(stdin ?? ""), stub);
        return (code, o.ToString(), e.ToString(), stub);
    }

    [Fact]
    public async Task Key_env_sends_the_variables_value_and_never_prints_it()
    {
        var r = await Run(["provider", "add", "groq", "--key-env", "MY_KEY", "--token", "t"], new Stub(Provider, System.Net.HttpStatusCode.Created),
            env: n => n == "MY_KEY" ? "gsk-secret" : null);
        Assert.Equal(0, r.Code);
        Assert.Contains("gsk-secret", r.Stub.Calls[0].Body);
        Assert.DoesNotContain("gsk-secret", r.Out + r.Err);
        Assert.DoesNotContain("--key-env", r.Err);
    }

    [Fact]
    public async Task Test_sends_the_model_given_after_a_space()
    {
        var r = await Run(["provider", "test", "ollama", "--model", "qwen3.5:4b", "--token", "t"],
            new Stub("""{"ok":true,"model":"qwen3.5:4b","latency_ms":5,"error":null}""", System.Net.HttpStatusCode.OK));
        Assert.Equal(0, r.Code);
        Assert.Contains("\"model\":\"qwen3.5:4b\"", r.Stub.Calls[0].Body);
    }

    [Fact]
    public async Task Key_dash_reads_one_line_from_stdin()
    {
        var r = await Run(["provider", "add", "groq", "--key", "-", "--token", "t"], new Stub(Provider, System.Net.HttpStatusCode.Created), stdin: "gsk-secret\nignored\n");
        Assert.Equal(0, r.Code);
        Assert.Contains("\"api_key\":\"gsk-secret\"", r.Stub.Calls[0].Body);
        Assert.DoesNotContain("gsk-secret", r.Out + r.Err);
        Assert.DoesNotContain("warn", r.Err, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Key_on_argv_warns_without_echoing_it()
    {
        var r = await Run(["provider", "add", "groq", "--key", "gsk-secret", "--token", "t"], new Stub(Provider, System.Net.HttpStatusCode.Created));
        Assert.Equal(0, r.Code);
        Assert.Contains("--key-env", r.Err);
        Assert.DoesNotContain("gsk-secret", r.Out + r.Err);
    }

    [Fact]
    public async Task Missing_key_env_variable_is_an_error()
    {
        var r = await Run(["provider", "add", "groq", "--key-env", "NOPE", "--token", "t"], new Stub(Provider, System.Net.HttpStatusCode.Created));
        Assert.Equal(1, r.Code);
        Assert.Contains("NOPE", r.Err);
        Assert.Empty(r.Stub.Calls);
    }

    [Fact]
    public async Task Provider_key_posts_a_key_and_hint_points_at_it()
    {
        var r = await Run(["provider", "key", "groq", "--key-env", "K", "--token", "t"], new Stub(Created, System.Net.HttpStatusCode.Created), env: n => n == "K" ? "gsk-secret" : null);
        Assert.Equal(0, r.Code);
        Assert.Equal("/v1/keys", r.Stub.Calls[0].Path);
        Assert.Contains("\"provider\":\"groq\"", r.Stub.Calls[0].Body);
        Assert.DoesNotContain("gsk-secret", r.Out + r.Err);

        var add = await Run(["provider", "add", "groq", "--token", "t"], new Stub(Provider, System.Net.HttpStatusCode.Created));
        Assert.Contains("provider key groq --key-env", add.Out);
    }

    [Fact]
    public async Task Provider_key_without_a_key_is_an_error()
    {
        var r = await Run(["provider", "key", "groq", "--token", "t"], new Stub(Created, System.Net.HttpStatusCode.Created));
        Assert.Equal(1, r.Code);
        Assert.Empty(r.Stub.Calls);
    }

    [Theory]
    [InlineData(400, "invalid_request", "bad slot")]
    [InlineData(502, "upstream_unreachable", "no answer")]
    public async Task Router_errors_show_code_and_message(int status, string code, string message)
    {
        var r = await Run(["map", "show", "--token", "t"],
            new Stub("{\"error\":{\"code\":\"" + code + "\",\"message\":\"" + message + "\"}}", (System.Net.HttpStatusCode)status));
        Assert.Equal(1, r.Code);
        Assert.Contains($"Router said {code}: {message}", r.Err);
        Assert.DoesNotContain("Couldn't reach", r.Err);
    }

    [Fact]
    public async Task Unparseable_and_empty_error_bodies_fall_back_to_the_status()
    {
        var html = await Run(["map", "show", "--token", "t"], new Stub("<html>nope</html>", System.Net.HttpStatusCode.BadGateway));
        Assert.Equal(1, html.Code);
        Assert.Contains("502", html.Err);
        var empty = await Run(["map", "show", "--token", "t"], new Stub("", System.Net.HttpStatusCode.Unauthorized));
        Assert.Contains("401", empty.Err);
        Assert.DoesNotContain("Couldn't reach", empty.Err);
    }

    [Fact]
    public async Task A_value_option_with_no_value_is_an_error()
    {
        var r = await Run(["provider", "add", "groq", "--key", "--token", "t"], new Stub(Provider, System.Net.HttpStatusCode.Created));
        Assert.Equal(1, r.Code);
        Assert.Contains("--key", r.Err);
        Assert.Empty(r.Stub.Calls);
    }

    [Fact]
    public async Task Equals_forms_work_for_url_and_token()
    {
        var r = await Run(["map", "show", "--token=t", "--url=http://127.0.0.1:9"], new Stub("""{"fable":[],"opus":[],"sonnet":[],"haiku":[]}""", System.Net.HttpStatusCode.OK));
        Assert.Equal(0, r.Code);
        Assert.Equal("http://127.0.0.1:9/v1/slots", r.Stub.Calls.Count == 1 ? "http://127.0.0.1:9" + r.Stub.Calls[0].Path : "");
    }

    [Fact]
    public async Task Missing_provider_goes_to_stderr()
    {
        var r = await Run(["provider", "models", "ghost", "--token", "t"], new Stub("[]", System.Net.HttpStatusCode.OK));
        Assert.Equal(1, r.Code);
        Assert.Contains("No provider called 'ghost'", r.Err);
        Assert.Empty(r.Out);
    }

    [Fact]
    public async Task Claude_with_a_bad_url_is_rejected_before_launch()
    {
        var r = await Run(["claude", "--url", "ftp://x", "--token", "t"], new Stub("", System.Net.HttpStatusCode.OK));
        Assert.Equal(1, r.Code);
        Assert.Contains("http or https", r.Err);
    }

    [Fact]
    public void Claude_args_handle_equals_forms_and_the_separator()
    {
        Assert.Equal(["-p", "hi"], ModelsCommand.ClaudeArguments(["claude", "--token=secret", "--url=http://x", "-p", "hi"]));
        Assert.Equal(["--", "--token", "keep", "--url=keep"], ModelsCommand.ClaudeArguments(["claude", "--token", "s", "--", "--token", "keep", "--url=keep"]));
    }
}
