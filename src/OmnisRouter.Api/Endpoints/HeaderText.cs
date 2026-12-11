namespace OmnisRouter.Api.Endpoints;

/// <summary>
/// Checks for text that ends up in an HTTP header. Kestrel refuses a header value with a control
/// character or non-ASCII in it, and by then the upstream has already answered, so such values are
/// refused at the door or cleaned before they reach a header.
/// </summary>
internal static class HeaderText
{
    /// <summary>True when every character is printable ASCII (space to tilde).</summary>
    public static bool IsPrintableAscii(string value) => value.All(c => c is >= ' ' and <= '~');

    /// <summary>True when the value holds any control character, CR and LF included.</summary>
    public static bool HasControlCharacter(string value) => value.Any(char.IsControl);

    /// <summary>Replaces anything that isn't printable ASCII with a question mark.</summary>
    public static string Sanitise(string value) =>
        IsPrintableAscii(value) ? value : string.Create(value.Length, value, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                span[i] = source[i] is >= ' ' and <= '~' ? source[i] : '?';
            }
        });
}
