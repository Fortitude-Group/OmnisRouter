using System.Collections.Concurrent;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

/// <summary>Models sitting out a rate limit, keyed by provider/model, until their Retry-After passes.</summary>
public sealed class ProviderBench(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _until = new(StringComparer.OrdinalIgnoreCase);

    public void Bench(ModelRef model, TimeSpan duration) => _until[model.ToString()] = _time.GetUtcNow() + duration;

    public bool IsBenched(ModelRef model, out TimeSpan remaining)
    {
        remaining = TimeSpan.Zero;
        if (!_until.TryGetValue(model.ToString(), out var until))
        {
            return false;
        }

        var left = until - _time.GetUtcNow();
        if (left <= TimeSpan.Zero)
        {
            _until.TryRemove(model.ToString(), out _);
            return false;
        }

        remaining = left;
        return true;
    }
}
