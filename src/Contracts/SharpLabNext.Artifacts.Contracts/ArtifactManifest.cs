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

public static class ArtifactRuntimeLaunchers
{
    public const string DotCl = "dotcl-v1";
    public const string DotClLanguageId = "lisp";
    public const string DotClToolchainId = "dotcl-stable";
    public const string DotClEntryAssembly = "runtime.dll";
    public const string DotClProcessorAssembly = "dotcl.user.fasl";
    public const string DotClLicense = "DotCL-MIT.txt";
    public const string DotClWindowsEntryAssembly = "dotcl/win-x64/runtime.dll";
    public const string DotClWindowsRuntimeDependencies = "dotcl/win-x64/runtime.deps.json";
    public const string DotClWindowsRuntimeConfig = "dotcl/win-x64/runtime.runtimeconfig.json";
    public const string DotClWindowsRuntimeSupportAssembly = "dotcl/win-x64/DotCL.Runtime.dll";
    public const string DotClWindowsCore = "dotcl/win-x64/dotcl.core";
    public const string DotClMetadataFeatureTag = "artifact.runtime-launcher.dotcl-v1";

    public static bool IsDotClProducer(ArtifactManifest manifest) => StringComparer.Ordinal.Equals(manifest.Producer.LanguageId, DotClLanguageId) && StringComparer.Ordinal.Equals(manifest.Producer.ToolchainId, DotClToolchainId);

    public static bool IsTrustedDotClManifest(ArtifactManifest manifest)
    {
        if (manifest.Metadata?.TryGetValue("runtimeLauncher", out var launcher) != true || !StringComparer.Ordinal.Equals(launcher, DotCl) || !IsDotClProducer(manifest) || !StringComparer.Ordinal.Equals(manifest.EntryAssembly, DotClEntryAssembly) || !manifest.MetadataFeatureTags.Contains(DotClMetadataFeatureTag, StringComparer.Ordinal))
            return false;
        return HasExactlyOne(manifest.Files, ArtifactFileRoles.PrimaryAssembly, DotClEntryAssembly) && HasExactlyOne(manifest.Files, ArtifactFileRoles.ProcessorAssembly, DotClProcessorAssembly) && HasExactlyOne(manifest.Files, ArtifactFileRoles.License, DotClLicense) && HasExactlyOne(manifest.Files, ArtifactFileRoles.RuntimeAsset, "DotCL.Runtime.dll") && HasExactlyOne(manifest.Files, ArtifactFileRoles.RuntimeAsset, "runtime.deps.json") && HasExactlyOne(manifest.Files, ArtifactFileRoles.RuntimeAsset, "runtime.runtimeconfig.json") && HasExactlyOne(manifest.Files, ArtifactFileRoles.RuntimeAsset, "dotcl.core") && HasExactlyOne(manifest.Files, ArtifactFileRoles.RuntimeAsset, DotClWindowsEntryAssembly) && HasExactlyOne(manifest.Files, ArtifactFileRoles.RuntimeAsset, DotClWindowsRuntimeDependencies) && HasExactlyOne(manifest.Files, ArtifactFileRoles.RuntimeAsset, DotClWindowsRuntimeConfig) && HasExactlyOne(manifest.Files, ArtifactFileRoles.RuntimeAsset, DotClWindowsRuntimeSupportAssembly) && HasExactlyOne(manifest.Files, ArtifactFileRoles.RuntimeAsset, DotClWindowsCore);
    }

    private static bool HasExactlyOne(IReadOnlyList<ArtifactFileDescriptor> files, string role, string path) => files.Count(file => StringComparer.Ordinal.Equals(file.Role, role) && StringComparer.Ordinal.Equals(file.Path, path)) == 1;
}
