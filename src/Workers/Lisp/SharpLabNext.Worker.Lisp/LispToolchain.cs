using System.Globalization;
using SharpLabNext.Contracts;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.Lisp;

public static class LispToolchain
{
    public const string LanguageId = "lisp";
    public const string ToolchainId = "dotcl-stable";
    public const string ArtifactFormat = "dotnet-managed-pe-v1";
    public const string CompilerVersion = "0.1.26";
    public const string CompilerCommit = "01894b57b65959eb6e5317e873c652b542454adc";
    public const string SourceUri = "https://github.com/dotcl/dotcl";
    public const string MetadataFeatureTag = SharpLabNext.Artifacts.Contracts.ArtifactRuntimeLaunchers.DotClMetadataFeatureTag;
    public const string EntryAssembly = "runtime.dll";
    public const string RuntimeDependenciesName = "runtime.deps.json";
    public const string RuntimeConfigName = "runtime.runtimeconfig.json";
    public const string RuntimeSupportAssemblyName = "DotCL.Runtime.dll";
    public const string CoreName = "dotcl.core";
    public const string UserFaslName = "dotcl.user.fasl";
    public const string LicenseName = SharpLabNext.Artifacts.Contracts.ArtifactRuntimeLaunchers.DotClLicense;
    public const string WindowsRuntimeDirectory = "win-x64";
}

public sealed record LispReferenceSetDefinition(string Id, string Path, string TargetFramework, string FrameworkVersion, string? Digest = null, string? AttestationPath = null);

public sealed record LispCompilerSandboxSettings(string Id, Uri BaseAddress);

public sealed record LispWorkerIdentity(string ReleaseId, string CompilerVersion, string CompilerCommit, string WorkerImageId)
{
    public BuildIdentity CreateBuildIdentity(string referenceSetId) => new(ReleaseId, LispToolchain.LanguageId, LispToolchain.ToolchainId, CompilerVersion, CompilerCommit, referenceSetId, WorkerImageId);
}

public sealed record LispWorkerSettings(LispWorkerIdentity Identity, CompilerProcessIsolationOptions BuildProcess, LispCompilerSandboxSettings CompilerSandbox, string WorkRoot, string DotclDirectory, string DotclRuntimePath, string DotclCorePath, IReadOnlyList<LispReferenceSetDefinition> ReferenceSets)
{
    public static LispWorkerSettings FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("Lisp");
        var defaults = CompilerProcessIsolationOptions.Default;
        var processSection = section.GetSection("BuildProcess");
        var process = new CompilerProcessIsolationOptions(
            Boolean(processSection["Enabled"], defaults.Enabled, "BuildProcess:Enabled"),
            PositiveInt(processSection["MaximumConcurrentProcesses"], defaults.MaximumConcurrentProcesses, "BuildProcess:MaximumConcurrentProcesses"),
            PositiveLong(processSection["MaximumWorkingSetBytes"], defaults.MaximumWorkingSetBytes, "BuildProcess:MaximumWorkingSetBytes"),
            PositiveInt(processSection["MaximumRequestBytes"], defaults.MaximumRequestBytes, "BuildProcess:MaximumRequestBytes"),
            PositiveInt(processSection["MaximumResponseBytes"], defaults.MaximumResponseBytes, "BuildProcess:MaximumResponseBytes"),
            PositiveInt(processSection["MaximumStandardErrorBytes"], defaults.MaximumStandardErrorBytes, "BuildProcess:MaximumStandardErrorBytes"),
            PositiveInt(processSection["MemoryPollIntervalMilliseconds"], defaults.MemoryPollIntervalMilliseconds, "BuildProcess:MemoryPollIntervalMilliseconds"));
        process.Validate();
        if (!process.Enabled)
            throw new InvalidOperationException("Lisp compiler sandbox execution cannot be disabled.");

        var runtimePath = FullPath(section["DotclRuntimePath"] ?? "/app/dotcl/runtime");
        var directory = FullPath(section["DotclDirectory"] ?? Path.GetDirectoryName(runtimePath) ?? throw new InvalidOperationException("The DotCL runtime directory is invalid."));
        var corePath = FullPath(section["DotclCorePath"] ?? Path.Combine(directory, LispToolchain.CoreName));
        var references = configuration.GetSection("ReferenceSets").GetChildren().Select(child => new LispReferenceSetDefinition(child.Key, Required(child["Path"], $"ReferenceSets:{child.Key}:Path"), Required(child["TargetFramework"], $"ReferenceSets:{child.Key}:TargetFramework"), Required(child["FrameworkVersion"], $"ReferenceSets:{child.Key}:FrameworkVersion"), child["Digest"], child["AttestationPath"])).OrderBy(static definition => definition.Id, StringComparer.Ordinal).ToArray();
        if (references.Length == 0)
            throw new InvalidOperationException("At least one Lisp reference set must be configured.");
        var sandboxSection = section.GetSection("CompilerSandbox");
        var sandboxId = Required(sandboxSection["Id"], "Lisp:CompilerSandbox:Id");
        if (!string.Equals(sandboxId, LispToolchain.ToolchainId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Lisp:CompilerSandbox:Id must be '{LispToolchain.ToolchainId}'.");
        var sandboxAddress = ParseHttpUri(Required(sandboxSection["BaseAddress"], "Lisp:CompilerSandbox:BaseAddress"));

        return new LispWorkerSettings(
            new LispWorkerIdentity(section["ReleaseId"] ?? "content", Pinned(section["CompilerVersion"], LispToolchain.CompilerVersion, "Lisp:CompilerVersion"), Pinned(section["CompilerCommit"], LispToolchain.CompilerCommit, "Lisp:CompilerCommit"), section["WorkerImageId"] ?? "sharplabnext/worker-lisp:content"),
            process,
            new LispCompilerSandboxSettings(sandboxId, sandboxAddress),
            FullPath(section["WorkRoot"] ?? Path.Combine(Path.GetTempPath(), "SharpLabNext", "lisp-worker")),
            directory,
            runtimePath,
            corePath,
            references);
    }

    private static string Pinned(string? value, string expected, string key)
    {
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value, "__pinned__", StringComparison.Ordinal))
            return expected;
        if (!string.Equals(value, expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Configuration value '{key}' must be the pinned value '{expected}'.");
        return value;
    }

    private static string Required(string? value, string key) => !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException($"Configuration value '{key}' is required.");

    private static string FullPath(string value) => Path.GetFullPath(Environment.ExpandEnvironmentVariables(value));

    private static Uri ParseHttpUri(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : throw new InvalidOperationException("Lisp:CompilerSandbox:BaseAddress must be an absolute HTTP URI.");

    private static int PositiveInt(string? value, int fallback, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result <= 0)
            throw new InvalidOperationException($"Configuration value 'Lisp:{key}' must be a positive integer.");
        return result;
    }

    private static long PositiveLong(string? value, long fallback, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result <= 0)
            throw new InvalidOperationException($"Configuration value 'Lisp:{key}' must be a positive integer.");
        return result;
    }

    private static bool Boolean(string? value, bool fallback, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (!bool.TryParse(value, out var result))
            throw new InvalidOperationException($"Configuration value 'Lisp:{key}' must be a boolean.");
        return result;
    }
}
