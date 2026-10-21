using System.Collections.Concurrent;
using SharpLabNext.Contracts;

namespace SharpLabNext.Gateway;

/// <summary>
/// Resolutions that build and runtime starts refer to by ID. Anyone can resolve (each workspace revision gets its own ID), so past
/// <see cref="MaximumResolutions"/> the expired resolutions and then the ones closest to expiring are dropped.
/// </summary>
public sealed class PipelineResolutionRegistry
{
    public const int MaximumResolutions = 10_000;

    private readonly ConcurrentDictionary<string, ResolveSelectionResponse> _resolutions = new(StringComparer.Ordinal);
    private readonly Lock _trimGate = new();

    public void Store(ResolveSelectionResponse resolution)
    {
        ArgumentNullException.ThrowIfNull(resolution);
        _resolutions[resolution.PipelineResolutionId] = resolution;
        if (_resolutions.Count > MaximumResolutions)
            Trim(DateTimeOffset.UtcNow);
    }

    public ResolveSelectionResponse? Get(string? resolutionId, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(resolutionId))
        {
            return null;
        }

        if (!_resolutions.TryGetValue(resolutionId, out var resolution))
        {
            return null;
        }

        if (resolution.ExpiresAt > now)
        {
            return resolution;
        }

        _resolutions.TryRemove(resolutionId, out _);
        return null;
    }

    private void Trim(DateTimeOffset now)
    {
        lock (_trimGate)
        {
            if (_resolutions.Count <= MaximumResolutions)
                return;
            foreach (var (id, resolution) in _resolutions)
            {
                if (resolution.ExpiresAt <= now)
                    _resolutions.TryRemove(id, out _);
            }
            // Trimming to three quarters leaves room, so a burst does not rescan on every store.
            var excess = _resolutions.Count - MaximumResolutions * 3 / 4;
            if (excess <= 0)
                return;
            foreach (var id in _resolutions.OrderBy(static pair => pair.Value.ExpiresAt).Take(excess).Select(static pair => pair.Key).ToList())
                _resolutions.TryRemove(id, out _);
        }
    }
}
