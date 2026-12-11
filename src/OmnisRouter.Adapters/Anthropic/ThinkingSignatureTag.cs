using OmnisRouter.Core.Model;

namespace OmnisRouter.Adapters.Anthropic;

/// <summary>
/// Marks a thinking signature that didn't come from Anthropic, so the router knows whose it is when
/// Claude Code sends it back: "omnis1.&lt;provider&gt;.&lt;original signature&gt;".
/// </summary>
public static class ThinkingSignatureTag
{
    private const string Prefix = "omnis1.";

    public static string Wrap(ProviderId origin, string? signature) => $"{Prefix}{origin}.{signature}";

    public static bool TryUnwrap(string? raw, out ProviderId origin, out string? signature)
    {
        origin = default;
        signature = raw;
        if (raw is null || !raw.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = raw[Prefix.Length..];
        var dot = rest.IndexOf('.');
        if (dot <= 0 || !ProviderId.TryParse(rest[..dot], out origin))
        {
            origin = default;
            return false;
        }

        var inner = rest[(dot + 1)..];
        signature = inner.Length == 0 ? null : inner;
        return true;
    }
}
