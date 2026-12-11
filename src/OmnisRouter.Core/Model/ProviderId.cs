using System.Text.RegularExpressions;

namespace OmnisRouter.Core.Model;

/// <summary>
/// Identity of an upstream provider: one of the four built-ins ("anthropic", "openai", "gemini",
/// "openrouter") or a user-added endpoint slug ("groq", "ollama", "my-vllm"). Always lower case.
/// </summary>
public readonly partial record struct ProviderId : IComparable<ProviderId>, IComparable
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

    /// <summary>
    /// Built-ins first, in <see cref="BuiltIns"/> order (the order the old enum had), then the rest by
    /// ordinal <see cref="Value"/>. An uninitialised default sorts before everything.
    /// </summary>
    public int CompareTo(ProviderId other)
    {
        if (_value is null || other._value is null)
        {
            return (_value is null ? 0 : 1).CompareTo(other._value is null ? 0 : 1);
        }

        var a = BuiltInIndex(_value);
        var b = BuiltInIndex(other._value);
        if (a != b)
        {
            return a.CompareTo(b);
        }

        return string.CompareOrdinal(_value, other._value);
    }

    int IComparable.CompareTo(object? obj) => obj switch
    {
        null => 1,
        ProviderId other => CompareTo(other),
        _ => throw new ArgumentException($"Object must be of type {nameof(ProviderId)}.", nameof(obj)),
    };

    private static int BuiltInIndex(string value)
    {
        for (var i = 0; i < BuiltIns.Count; i++)
        {
            if (BuiltIns[i]._value == value)
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex SlugPattern();
}
