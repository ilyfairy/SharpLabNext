using SharpLabNext.Contracts;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.Lisp;

public sealed record LoadedLispReferenceSet(LispReferenceSetDefinition Definition, ReferenceSetAttestation Attestation);

public sealed class LispReferenceSetProvider
{
    private readonly IReadOnlyDictionary<string, LoadedLispReferenceSet> _referenceSets;

    public LispReferenceSetProvider(IReadOnlyList<LispReferenceSetDefinition> definitions, bool requireAttestation)
    {
        var referenceSets = new Dictionary<string, LoadedLispReferenceSet>(StringComparer.Ordinal);
        foreach (var definition in definitions)
        {
            var root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(definition.Path));
            if (!Directory.Exists(root))
                throw new InvalidDataException($"Lisp reference set '{definition.Id}' does not exist.");
            if (!Directory.EnumerateFiles(root, "*.dll", SearchOption.TopDirectoryOnly).Any())
                throw new InvalidDataException($"Lisp reference set '{definition.Id}' contains no assemblies.");
            var attestation = ReferenceSetAttestationReader.LoadAndVerify(root, definition.Id, definition.TargetFramework, definition.FrameworkVersion, definition.Digest, requireAttestation, definition.AttestationPath);
            if (!referenceSets.TryAdd(definition.Id, new LoadedLispReferenceSet(definition with { Path = root }, attestation)))
                throw new InvalidDataException($"Duplicate Lisp reference set '{definition.Id}'.");
        }
        _referenceSets = referenceSets;
    }

    public IReadOnlyList<ReferenceSetAttestation> Attestations => _referenceSets.Values.Select(static value => value.Attestation).ToArray();

    public LoadedLispReferenceSet Get(string id) => _referenceSets.TryGetValue(id, out var referenceSet) ? referenceSet : throw new LispReferenceSetUnavailableException($"Lisp reference set '{id}' is unavailable.");
}
