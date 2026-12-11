using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

/// <summary>Reads which Claude family a model name belongs to (claude-opus-5-5[1m] is opus).</summary>
public static class SlotParser
{
    private static readonly (string Word, ClaudeSlot Slot)[] Families =
    [
        ("fable", ClaudeSlot.Fable),
        ("opus", ClaudeSlot.Opus),
        ("sonnet", ClaudeSlot.Sonnet),
        ("haiku", ClaudeSlot.Haiku),
    ];

    public static bool TryParse(string? model, out ClaudeSlot slot)
    {
        slot = default;
        if (string.IsNullOrWhiteSpace(model))
        {
            return false;
        }

        var tokens = StripContext(model).Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || (tokens.Length > 1 && tokens[0] != "claude"))
        {
            return false;
        }

        foreach (var (word, value) in Families)
        {
            if (tokens.Contains(word))
            {
                slot = value;
                return true;
            }
        }

        return false;
    }

    /// <summary>The model id without a "[1m]" context suffix or a trailing -YYYYMMDD date, for pricing.</summary>
    public static string BaseModelId(string model)
    {
        var name = StripContext(model);
        var dash = name.LastIndexOf('-');
        if (dash > 0 && name.Length - dash - 1 == 8 && name[(dash + 1)..].All(char.IsAsciiDigit))
        {
            name = name[..dash];
        }

        return name;
    }

    private static string StripContext(string model)
    {
        var name = model.Trim().ToLowerInvariant();
        var bracket = name.IndexOf('[');
        return bracket >= 0 ? name[..bracket] : name;
    }
}
