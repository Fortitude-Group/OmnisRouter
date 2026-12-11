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
        var changed = false;
        var messages = new List<Message>(request.Messages.Count);

        foreach (var message in request.Messages)
        {
            var kept = message.Parts
                .Where(p => p is not ThinkingPart t || (canThink && t.OriginProvider == target.Provider))
                .ToList();

            if (kept.Count == message.Parts.Count || kept.Count == 0)
            {
                messages.Add(message);
                continue;
            }

            changed = true;
            messages.Add(message with { Parts = kept });
        }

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
}
