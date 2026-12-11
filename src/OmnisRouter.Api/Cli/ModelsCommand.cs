using System.Diagnostics;
using OmnisRouter.LocalProxy;

namespace OmnisRouter.Api.Cli;

/// <summary>
/// `omnisrouter provider|map|claude`: client commands against a running router. The router URL and
/// token come from --url/--token, else OMNISROUTER_URL/OMNISROUTER_TOKEN, else http://127.0.0.1:8787.
/// </summary>
internal static class ModelsCommand
{
    public const string Usage = """
        omnisrouter provider presets
        omnisrouter provider list
        omnisrouter provider add <preset> [--key <key>]
        omnisrouter provider add --custom <base-url> --kind openai|anthropic --id <id> [--name <name>] [--auth bearer|x_api_key|none] [--key <key>]
        omnisrouter provider test <id> [--model <model>]
        omnisrouter provider models <id> [--refresh]
        omnisrouter provider remove <id>
        omnisrouter map <fable|opus|sonnet|haiku> <provider/model> [<provider/model> ...]
        omnisrouter map show
        omnisrouter map clear <slot>
        omnisrouter claude [claude arguments...]

        Every command takes --url <router url> and --token <router token>, or reads OMNISROUTER_URL and OMNISROUTER_TOKEN.
        """;

    public static bool Handles(string[] args) => args.Length > 0 && args[0] is "provider" or "map" or "claude";

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, Func<string, string?> env)
    {
        var (positional, options) = Split(args);
        var url = options.GetValueOrDefault("url") ?? env("OMNISROUTER_URL") ?? "http://127.0.0.1:8787";
        var token = options.GetValueOrDefault("token") ?? env("OMNISROUTER_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            error.WriteLine("A router token is needed. Pass --token or set OMNISROUTER_TOKEN.");
            return 1;
        }

        if (positional[0] == "claude")
        {
            return RunClaude(url, token, ClaudeArguments(args), error);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
        {
            error.WriteLine("The router URL must be an http or https address.");
            return 1;
        }

        using var http = new HttpClient { BaseAddress = baseUri };
        var client = new RouterManagementClient(http, token);

        try
        {
            return (positional[0], positional.ElementAtOrDefault(1)) switch
            {
                ("provider", "presets") => await PresetsAsync(client, output),
                ("provider", "list") => await ListAsync(client, output),
                ("provider", "add") => await AddAsync(client, positional, options, output, error),
                ("provider", "test") when positional.Count > 2 => await TestAsync(client, positional[2], options, output),
                ("provider", "models") when positional.Count > 2 => await ModelsAsync(client, positional[2], options.ContainsKey("refresh"), output),
                ("provider", "remove") when positional.Count > 2 => await RemoveAsync(client, positional[2], output),
                ("map", "show") => await ShowAsync(client, output),
                ("map", "clear") when positional.Count > 2 => await SetSlotAsync(client, positional[2], [], output, error),
                ("map", { } slot) when positional.Count > 2 => await SetSlotAsync(client, slot, positional.Skip(2).ToList(), output, error),
                _ => UsageError(error),
            };
        }
        catch (HttpRequestException ex)
        {
            error.WriteLine($"Couldn't reach the router at {url}: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> PresetsAsync(RouterManagementClient client, TextWriter output)
    {
        foreach (var p in await client.ListPresetsAsync())
        {
            output.WriteLine($"{p.Id,-12} {p.DisplayName,-28} {p.BaseUrl}{(p.KeyUrl is null ? "" : $"  (key: {p.KeyUrl})")}");
        }

        return 0;
    }

    private static async Task<int> ListAsync(RouterManagementClient client, TextWriter output)
    {
        foreach (var p in await client.ListProvidersAsync())
        {
            var key = p.IsLocal ? "local" : p.HasKey ? "key set" : "no key";
            output.WriteLine($"{p.Id,-12} {p.DisplayName,-28} {key,-8} {p.Models.Count} models{(p.BuiltIn ? "  (built in)" : "")}");
        }

        return 0;
    }

    private static async Task<int> AddAsync(RouterManagementClient client, List<string> positional, Dictionary<string, string> options, TextWriter output, TextWriter error)
    {
        ProviderInfo added;
        if (options.TryGetValue("custom", out var baseUrl))
        {
            if (!options.TryGetValue("id", out var id) || !options.TryGetValue("kind", out var kind) || kind is not ("openai" or "anthropic"))
            {
                error.WriteLine("A custom provider needs --id and --kind openai|anthropic.");
                return 1;
            }

            added = await client.AddCustomProviderAsync(
                id, $"{kind}_compatible", options.GetValueOrDefault("name") ?? id, baseUrl,
                options.GetValueOrDefault("auth") ?? "bearer", options.GetValueOrDefault("key"));
        }
        else if (positional.Count > 2)
        {
            added = await client.AddProviderFromPresetAsync(positional[2], options.GetValueOrDefault("key"));
        }
        else
        {
            return UsageError(error);
        }

        output.WriteLine($"Added {added.DisplayName} as '{added.Id}'.");
        if (!added.IsLocal && !added.HasKey)
        {
            output.WriteLine($"It has no key yet. Run: omnisrouter provider add {added.Id} --key <key>, or add one in the tray.");
        }

        return 0;
    }

    private static async Task<int> TestAsync(RouterManagementClient client, string id, Dictionary<string, string> options, TextWriter output)
    {
        var result = await client.TestProviderAsync(id, options.GetValueOrDefault("model"));
        output.WriteLine(result.Ok
            ? $"{id}/{result.Model} answered in {result.LatencyMs} ms."
            : $"{id}/{result.Model} failed after {result.LatencyMs} ms: {result.Error}");
        return result.Ok ? 0 : 2;
    }

    private static async Task<int> ModelsAsync(RouterManagementClient client, string id, bool refresh, TextWriter output)
    {
        var provider = refresh
            ? await client.RefreshModelsAsync(id)
            : (await client.ListProvidersAsync()).FirstOrDefault(p => p.Id == id);
        if (provider is null)
        {
            output.WriteLine($"No provider called '{id}'.");
            return 1;
        }

        foreach (var m in provider.Models)
        {
            output.WriteLine($"{provider.Id}/{m.Id,-40} {m.PriceTag(provider.IsLocal)}");
        }

        return 0;
    }

    private static async Task<int> RemoveAsync(RouterManagementClient client, string id, TextWriter output)
    {
        var removed = await client.RemoveProviderAsync(id);
        output.WriteLine(removed == 0 ? $"Removed '{id}'." : $"Removed '{id}' and {removed} slot entr{(removed == 1 ? "y" : "ies")} that used it.");
        return 0;
    }

    private static async Task<int> ShowAsync(RouterManagementClient client, TextWriter output)
    {
        foreach (var (slot, chain) in await client.GetSlotsAsync())
        {
            output.WriteLine($"{slot,-7} {(chain.Count == 0 ? "scorer (not mapped)" : string.Join("  ->  ", chain))}");
        }

        return 0;
    }

    private static async Task<int> SetSlotAsync(RouterManagementClient client, string slot, List<string> chain, TextWriter output, TextWriter error)
    {
        if (slot is not ("fable" or "opus" or "sonnet" or "haiku"))
        {
            error.WriteLine("The slot must be fable, opus, sonnet or haiku.");
            return 1;
        }

        var slots = (await client.GetSlotsAsync()).ToDictionary(kv => kv.Key, kv => kv.Value);
        slots[slot] = chain;
        await client.PutSlotsAsync(slots);
        output.WriteLine(chain.Count == 0 ? $"{slot} now goes to the scorer." : $"{slot}: {string.Join("  ->  ", chain)}");
        return 0;
    }

    /// <summary>Everything after `claude` except --url and --token and the value after each.</summary>
    internal static string[] ClaudeArguments(string[] args)
    {
        var kept = new List<string>();
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] is "--url" or "--token")
            {
                i++;
                continue;
            }

            kept.Add(args[i]);
        }

        return [.. kept];
    }

    private static int RunClaude(string url, string token, string[] claudeArgs, TextWriter error)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "claude.cmd" : "claude") { UseShellExecute = false };
        foreach (var arg in claudeArgs)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["ANTHROPIC_BASE_URL"] = url;
        start.Environment["ANTHROPIC_AUTH_TOKEN"] = token;
        start.Environment.Remove("ANTHROPIC_API_KEY");

        try
        {
            using var process = Process.Start(start)!;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            error.WriteLine("Couldn't start Claude Code. Is it installed and on your PATH?");
            return 1;
        }
    }

    private static int UsageError(TextWriter error)
    {
        error.WriteLine(Usage);
        return 1;
    }

    private static (List<string> Positional, Dictionary<string, string> Options) Split(string[] args)
    {
        var positional = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var name = args[i][2..];
                var hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && name is not "refresh";
                options[name] = hasValue ? args[++i] : "true";
            }
            else
            {
                positional.Add(args[i]);
            }
        }

        return (positional, options);
    }
}
