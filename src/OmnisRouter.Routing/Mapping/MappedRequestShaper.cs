using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

/// <summary>
/// Fits a request to the mapped model it's about to go to. Thinking blocks signed by a different
/// provider are removed (a signature can't be replayed elsewhere). If the target can't think at all,
/// every thinking block and the thinking config go, which is what Claude Code itself sends after a
/// model switch.
/// </summary>
public static class MappedRequestShaper
{
    private const RequestCapabilities ThinkingFlags =
        RequestCapabilities.Thinking | RequestCapabilities.ThinkingWithSignature | RequestCapabilities.NumericReasoningBudget;

    public static ChatRequest Shape(ChatRequest request, ModelRef target)
    {
        var canThink = target.Supports(ModelCapabilities.Thinking);
        var messages = Filter(request, t => canThink && t.OriginProvider == target.Provider, out var changed);

        if (canThink)
        {
            if (!changed)
            {
                return request;
            }

            var stillSigned = messages.Any(m => m.Parts.OfType<ThinkingPart>().Any(t => t.Signature is not null));
            return request with
            {
                Messages = messages,
                CapabilitiesUsed = stillSigned
                    ? request.CapabilitiesUsed
                    : request.CapabilitiesUsed & ~RequestCapabilities.ThinkingWithSignature,
            };
        }

        if (!changed && request.Thinking is null && (request.CapabilitiesUsed & ThinkingFlags) == 0)
        {
            return request;
        }

        return request with
        {
            Messages = messages,
            Thinking = null,
            CapabilitiesUsed = request.CapabilitiesUsed & ~ThinkingFlags,
        };
    }

    /// <summary>
    /// Removes only the thinking blocks another provider signed, for a request going to
    /// <paramref name="target"/>. Unattributed thinking is taken as Anthropic's own and kept. The
    /// thinking config is left alone, so this is safe on the scored path.
    /// </summary>
    public static ChatRequest StripForeignThinking(ChatRequest request, ProviderId target)
    {
        var messages = Filter(request, t => t.OriginProvider is null || t.OriginProvider == target, out var changed);
        if (!changed)
        {
            return request;
        }

        var stillSigned = messages.Any(m => m.Parts.OfType<ThinkingPart>().Any(t => t.Signature is not null));
        return request with
        {
            Messages = messages,
            CapabilitiesUsed = stillSigned
                ? request.CapabilitiesUsed
                : request.CapabilitiesUsed & ~RequestCapabilities.ThinkingWithSignature,
        };
    }

    /// <summary>
    /// Keeps the thinking parts <paramref name="keep"/> accepts. A turn left with no parts at all
    /// (it held nothing but dropped thinking) is removed, since an empty turn is invalid and keeping
    /// it whole would send the very blocks being dropped.
    /// </summary>
    private static List<Message> Filter(ChatRequest request, Func<ThinkingPart, bool> keep, out bool changed)
    {
        changed = false;
        var messages = new List<Message>(request.Messages.Count);

        foreach (var message in request.Messages)
        {
            var kept = message.Parts.Where(p => p is not ThinkingPart t || keep(t)).ToList();
            if (kept.Count == message.Parts.Count)
            {
                messages.Add(message);
                continue;
            }

            changed = true;
            if (kept.Count > 0)
            {
                messages.Add(message with { Parts = kept });
            }
        }

        return messages;
    }
}
