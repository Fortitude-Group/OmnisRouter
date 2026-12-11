using System.Text.RegularExpressions;

namespace OmnisRouter.Core.Model;

/// <summary>
/// Identity of an upstream provider: one of the four built-ins ("anthropic", "openai", "gemini",
/// "openrouter") or a user-added endpoint slug ("groq", "ollama", "my-vllm"). Always lower case.
/// </summary>
public readonly partial record struct ProviderId
{
    private readonly string? _value;

    public ProviderId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var normalised = value.Trim().ToLowerInvariant();
        if (!SlugPattern().IsMatch(normalised))
        {
            throw new ArgumentException(
                $"'{value}' is not a valid provider id: use a-z, 0-9 and '-', up to 32 characters, starting with a letter or digit.",
                nameof(value));
        }

        _value = normalised;
    }

    public string Value => _value ?? throw new InvalidOperationException("ProviderId was not initialised.");

    public static ProviderId Anthropic { get; } = new("anthropic");
    public static ProviderId OpenAI { get; } = new("openai");
    public static ProviderId Gemini { get; } = new("gemini");
    public static ProviderId OpenRouter { get; } = new("openrouter");

    public static IReadOnlyList<ProviderId> BuiltIns { get; } = [Anthropic, OpenAI, Gemini, OpenRouter];

    public bool IsBuiltIn => BuiltIns.Contains(this);

    public static bool TryParse(string? value, out ProviderId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalised = value.Trim().ToLowerInvariant();
        if (!SlugPattern().IsMatch(normalised))
        {
            return false;
        }

        id = new ProviderId(normalised);
        return true;
    }

    public static ProviderId Parse(string value) => new(value);

    public override string ToString() => Value;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex SlugPattern();
}
