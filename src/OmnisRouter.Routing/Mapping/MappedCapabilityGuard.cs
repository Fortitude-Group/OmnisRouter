using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

/// <summary>
/// The guard for user-mapped models. The user picked the model, so only what can't be degraded is
/// refused: images to a model that can't see, and tools to a model that can't call them. Thinking is
/// degraded by <see cref="MappedRequestShaper"/> instead. Cache pins are simply not guaranteed on
/// mapped models, because cache hygiene doesn't run on the mapped path.
/// </summary>
public sealed class MappedCapabilityGuard : ICapabilityGuard
{
    public GuardResult Check(ChatRequest request, ModelRef candidate)
    {
        if (request.CapabilitiesUsed.HasFlag(RequestCapabilities.Vision) && !candidate.Supports(ModelCapabilities.Vision))
        {
            return GuardResult.Refuse("vision_unsupported", "The mapped model can't take images.");
        }

        if (request.CapabilitiesUsed.HasFlag(RequestCapabilities.Tools) && !candidate.Supports(ModelCapabilities.Tools))
        {
            return GuardResult.Refuse("tools_unsupported", "The mapped model can't call tools.");
        }

        return GuardResult.Ok;
    }
}
