using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using SharpLabNext.Contracts;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.LanguageWorker.Sdk;

/// <summary>An installed reference set and its reference assemblies, in ordinal file-name order.</summary>
public sealed record LoadedReferenceSet(ReferenceSet Set, IReadOnlyList<string> AssemblyPaths)
{
    public ReferenceSetInfo Info => Set.Info;
}

/// <summary>The reference sets a compiler worker compiles against (<c>ReferenceSets:Root</c> and <c>ReferenceSets:&lt;id&gt;</c>), checked once at startup.</summary>
public sealed class ReferenceSetCatalog
{
    private readonly Dictionary<string, LoadedReferenceSet> _sets = new(StringComparer.Ordinal);

    public ReferenceSetCatalog(IEnumerable<ReferenceSet> sets)
    {
        ArgumentNullException.ThrowIfNull(sets);
        foreach (var set in sets)
        {
            if (!Directory.Exists(set.Path))
                throw new InvalidDataException($"Reference set '{set.Id}' does not exist.");
            var assemblies = Directory.EnumerateFiles(set.Path, "*.dll", SearchOption.TopDirectoryOnly).OrderBy(static path => Path.GetFileName(path), StringComparer.Ordinal).ToArray();
            if (assemblies.Length == 0)
                throw new InvalidDataException($"Reference set '{set.Id}' contains no assemblies.");
            if (!_sets.TryAdd(set.Id, new LoadedReferenceSet(set, assemblies)))
                throw new InvalidDataException($"Duplicate reference set '{set.Id}'.");
        }
        if (_sets.Count == 0)
            throw new InvalidOperationException("At least one reference set must be installed.");
    }

    public static ReferenceSetCatalog FromConfiguration(IConfiguration configuration, string contentRoot) => new(ReferenceSetDirectory.Load(configuration, contentRoot));

    public IReadOnlyList<ReferenceSetInfo> Installed => _sets.Values.Select(static set => set.Info).OrderBy(static info => info.Id, StringComparer.Ordinal).ToArray();

    public LoadedReferenceSet Get(string id) =>
        _sets.TryGetValue(id, out var set) ? set : throw new LanguageWorkerRequestException("unsupported-reference-set", $"Reference set '{id}' is unavailable.", StatusCodes.Status503ServiceUnavailable);
}
