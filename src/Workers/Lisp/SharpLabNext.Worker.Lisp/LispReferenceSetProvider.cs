using SharpLabNext.Contracts;

namespace SharpLabNext.Worker.Lisp;

public sealed record LoadedLispReferenceSet(LispReferenceSetDefinition Definition);

public sealed class LispReferenceSetProvider
{
    private readonly IReadOnlyDictionary<string, LoadedLispReferenceSet> _referenceSets;

    public LispReferenceSetProvider(IReadOnlyList<LispReferenceSetDefinition> definitions)
    {
        var referenceSets = new Dictionary<string, LoadedLispReferenceSet>(StringComparer.Ordinal);
        foreach (var definition in definitions)
        {
            var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(definition.Path));
            if (!Directory.Exists(root))
                throw new InvalidDataException($"Lisp reference set '{definition.Id}' does not exist.");
            if (!Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly).Any())
                throw new InvalidDataException($"Lisp reference set '{definition.Id}' contains no assemblies.");
            if (!referenceSets.TryAdd(definition.Id, new LoadedLispReferenceSet(definition with { Path = root })))
                throw new InvalidDataException($"Duplicate Lisp reference set '{definition.Id}'.");
        }
        _referenceSets = referenceSets;
    }

    public IReadOnlyList<ReferenceSetInfo> Installed => _referenceSets.Values.Select(static item => new ReferenceSetInfo(item.Definition.Id, item.Definition.TargetFramework, item.Definition.FrameworkVersion)).OrderBy(static item => item.Id, StringComparer.Ordinal).ToArray();

    public LoadedLispReferenceSet Get(string id) => _referenceSets.TryGetValue(id, out var referenceSet) ? referenceSet : throw new LispReferenceSetUnavailableException($"Lisp reference set '{id}' is unavailable.");
}
