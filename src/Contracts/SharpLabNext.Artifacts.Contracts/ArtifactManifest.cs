using SharpLabNext.Contracts;

namespace SharpLabNext.Artifacts.Contracts;

public sealed record ArtifactManifest(
    int ManifestVersion,
    ArtifactRef ArtifactId,
    ArtifactProducer Producer,
    string ReferenceSetId,
    string TargetFramework,
    string ArtifactFormat,
    ArtifactRuntimeRequirement RuntimeRequirement,
    IReadOnlyList<string> MetadataFeatureTags,
    BuildOutputKind OutputKind,
    string EntryAssembly,
    string? EntryPoint,
    IReadOnlyList<ArtifactFileDescriptor> Files,
    ArtifactDerivation? Derivation = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

public sealed record ArtifactProducer(string ReleaseId, string LanguageId, string ToolchainId, string CompilerVersion, string? CompilerCommit, string WorkerImageId);

public sealed record ArtifactRuntimeRequirement(string Family, IReadOnlyList<FrameworkRequirement> Frameworks, string Architecture, IReadOnlyList<string> RequiredRuntimeFeatureTags);

public sealed record FrameworkRequirement(string Name, string MinimumVersion);

public sealed record ArtifactFileDescriptor(string Role, string Path, long Size, string Digest);

public sealed record ArtifactDerivation(ArtifactRef ParentArtifactId, string ProcessorId, string ProcessorVersion, string OptionsDigest);

public static class ArtifactFileRoles
{
    public const string License = "license";
    public const string PrimaryAssembly = "primary-assembly";
    public const string ProcessorAssembly = "processor-assembly";
    public const string RuntimeAsset = "runtime-asset";
}

/// <summary>
/// An artifact that starts through a language runtime instead of its own entry point names its launcher in
/// <see cref="ArtifactManifest.Metadata"/>[<see cref="MetadataKey"/>] and carries the metadata feature tag <see cref="Tag"/>;
/// the runtime profile defines what the launcher runs and which files it needs.
/// </summary>
public static class ArtifactRuntimeLaunchers
{
    public const string MetadataKey = "runtimeLauncher";
    public const string TagPrefix = "artifact.runtime-launcher.";

    public static string Tag(string launcherId) => TagPrefix + launcherId;

    public static string? LauncherId(ArtifactManifest manifest) => manifest.Metadata?.TryGetValue(MetadataKey, out var launcherId) == true ? launcherId : null;
}
