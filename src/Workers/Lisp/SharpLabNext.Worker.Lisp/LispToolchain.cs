using System.Security.Cryptography;
using System.Text;
using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.Lisp;

public sealed record LispCompilerSandboxSettings(string Id, Uri BaseAddress);

/// <summary>The pinned DotCL runtime, the Supervisor compiler sandbox that runs it and the sandbox limits (<c>Worker:*</c>).</summary>
public sealed record LispSettings(CompilerProcessIsolationOptions BuildProcess, LispCompilerSandboxSettings CompilerSandbox, string WorkRoot, string DotclDirectory, string DotclRuntimePath, string DotclCorePath)
{
    public static LispSettings FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = WorkerConfiguration.Section(configuration);
        var runtimePath = FullPath(section["DotclRuntimePath"] ?? "/app/dotcl/runtime");
        var directory = FullPath(section["DotclDirectory"] ?? Path.GetDirectoryName(runtimePath) ?? throw new InvalidOperationException("The DotCL runtime directory is invalid."));
        var sandbox = section.GetSection("CompilerSandbox");
        var sandboxId = sandbox["Id"] is { Length: > 0 } id ? id : throw new InvalidOperationException("Configuration value 'Worker:CompilerSandbox:Id' is required.");
        if (!string.Equals(sandboxId, LispToolchain.ToolchainId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Worker:CompilerSandbox:Id must be '{LispToolchain.ToolchainId}'.");
        var sandboxAddress = Uri.TryCreate(sandbox["BaseAddress"], UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : throw new InvalidOperationException("Worker:CompilerSandbox:BaseAddress must be an absolute HTTP URI.");
        return new LispSettings(
            WorkerConfiguration.BuildProcess(configuration),
            new LispCompilerSandboxSettings(sandboxId, sandboxAddress),
            FullPath(section["WorkRoot"] ?? Path.Combine(Path.GetTempPath(), "SharpLabNext", "lisp-worker")),
            directory,
            runtimePath,
            FullPath(section["DotclCorePath"] ?? Path.Combine(directory, LispToolchain.CoreName)));
    }

    private static string FullPath(string value) => Path.GetFullPath(Environment.ExpandEnvironmentVariables(value));
}

/// <summary>
/// Compiles a Common Lisp workspace with DotCL in the Supervisor's compiler sandbox, then packs the user's FASL with the pinned
/// Linux and Windows DotCL runtimes; the artifact starts through the <see cref="RuntimeLauncherId"/> runtime launcher.
/// </summary>
public sealed class LispToolchain(ICompilerProcessRunner sandbox, LispSettings settings, ReferenceSetCatalog referenceSets, LanguageWorkerCapabilityManifest manifest) : ICompilerToolchain
{
    public const string LanguageId = "lisp";
    public const string ToolchainId = "dotcl-stable";
    public const string ArtifactFormat = "dotnet-managed-pe-v1";
    public const string SourceUri = "https://github.com/dotcl/dotcl";
    // The runtime launcher declared in worker.json (runtimeLaunchers); runtime profiles carry its definition.
    public const string RuntimeLauncherId = "dotcl-v1";
    public const string MetadataFeatureTag = ArtifactRuntimeLaunchers.TagPrefix + RuntimeLauncherId;
    public const string EntryAssembly = "runtime.dll";
    public const string RuntimeDependenciesName = "runtime.deps.json";
    public const string RuntimeConfigName = "runtime.runtimeconfig.json";
    public const string RuntimeSupportAssemblyName = "DotCL.Runtime.dll";
    public const string CoreName = "dotcl.core";
    public const string UserFaslName = "dotcl.user.fasl";
    public const string LicenseName = "DotCL-MIT.txt";
    public const string WindowsRuntimeDirectory = "win-x64";
    // The Windows (Wine) copy of the DotCL runtime travels inside the artifact under this directory.
    public const string WindowsArtifactDirectory = "dotcl/win-x64";

    public static CompilerChildOptions ChildOptions { get; } = new("DotCL", "sandbox");

    internal static WorkspacePolicy Policy { get; } = new("Lisp", [".lisp", ".cl"], SingleFile: false, [BuildOutputKind.Console])
    {
        ValidateSource = static file => LispSourcePolicy.Validate(file.Text),
        AcceptsLanguageVersion = static (languageVersion, _) => languageVersion is "default" or "latest"
    };

    public WorkspacePolicy WorkspacePolicy => Policy;

    public async Task<CompileOutcome> CompileAsync(CompileContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        var referenceSet = referenceSets.Get(request.ReferenceSetId);
        var remaining = request.DeadlineUtc - DateTimeOffset.UtcNow;
        var maximum = TimeSpan.FromMilliseconds(manifest.Limits.MaximumBuildMilliseconds);
        var response = await CompilerChildClient.RunAsync<BuildRequest, LispCompilerResponse>(sandbox, LispCompilerChild.ChildArgument, request, remaining < maximum ? remaining : maximum, ChildOptions, cancellationToken).ConfigureAwait(false);
        ValidateResponse(request, response, context.Workspace.Snapshot);
        // Compile Check reports whether the source compiled; emitting the FASL only matters for an artifact.
        if (request.Target == BuildTarget.CompileCheck)
            return new CompileOutcome(response.CompilationSucceeded, response.Diagnostics);
        if (!response.CompilationSucceeded || !response.EmitSucceeded)
            return new CompileOutcome(false, response.Diagnostics) { FailureOutcome = response.CompilationSucceeded ? BuildOutcome.EmitFailed : BuildOutcome.CompilationFailed };

        var windows = WindowsRuntimeDirectory;
        var files = new List<LanguageArtifactFile>
        {
            new(ArtifactFileRoles.PrimaryAssembly, EntryAssembly, ReadAsset(EntryAssembly)),
            new(ArtifactFileRoles.RuntimeAsset, RuntimeSupportAssemblyName, ReadAsset(RuntimeSupportAssemblyName)),
            new(ArtifactFileRoles.RuntimeAsset, RuntimeDependenciesName, ReadAsset(RuntimeDependenciesName)),
            new(ArtifactFileRoles.RuntimeAsset, RuntimeConfigName, ReadAsset(RuntimeConfigName)),
            new(ArtifactFileRoles.RuntimeAsset, CoreName, ReadAsset(CoreName)),
            new(ArtifactFileRoles.RuntimeAsset, $"{WindowsArtifactDirectory}/{EntryAssembly}", ReadAsset(Path.Combine(windows, EntryAssembly))),
            new(ArtifactFileRoles.RuntimeAsset, $"{WindowsArtifactDirectory}/{RuntimeDependenciesName}", ReadAsset(Path.Combine(windows, RuntimeDependenciesName))),
            new(ArtifactFileRoles.RuntimeAsset, $"{WindowsArtifactDirectory}/{RuntimeConfigName}", ReadAsset(Path.Combine(windows, RuntimeConfigName))),
            new(ArtifactFileRoles.RuntimeAsset, $"{WindowsArtifactDirectory}/{RuntimeSupportAssemblyName}", ReadAsset(Path.Combine(windows, RuntimeSupportAssemblyName))),
            new(ArtifactFileRoles.RuntimeAsset, $"{WindowsArtifactDirectory}/{CoreName}", ReadAsset(Path.Combine(windows, CoreName))),
            new(ArtifactFileRoles.License, LicenseName, ReadAsset(LicenseName)),
            new(ArtifactFileRoles.ProcessorAssembly, UserFaslName, response.Fasl)
        };
        var sourceOrder = string.Join('\n', context.Workspace.Files.Select(static file => file.Path));
        var artifact = new LanguageArtifactDefinition(
            ArtifactFormat,
            "Common Lisp",
            referenceSet.Set.Id,
            referenceSet.Set.TargetFramework,
            new ArtifactRuntimeRequirement("coreclr", [new FrameworkRequirement("Microsoft.NETCore.App", referenceSet.Set.Version)], "x64", []),
            [MetadataFeatureTag],
            BuildOutputKind.Console,
            EntryAssembly,
            "DotCL.Program::Main",
            files,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["compiler"] = "DotCL",
                ["compilerVersion"] = context.Identity.CompilerVersion,
                ["compilerCommit"] = context.Identity.CompilerCommit ?? string.Empty,
                ["compilerSourceUri"] = SourceUri,
                ["portablePdb"] = "false",
                ["dotnetInvoke"] = "supported",
                [ArtifactRuntimeLaunchers.MetadataKey] = RuntimeLauncherId,
                ["offlinePolicy"] = "nuget:require, nuget:resolve, and Quicklisp are disabled",
                ["sourceOrderSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceOrder)))
            });
        return new CompileOutcome(true, response.Diagnostics, artifact);
    }

    /// <summary>The worker refuses to start without every DotCL runtime file the artifacts carry.</summary>
    internal static void ValidateRuntimeAssets(LispSettings settings)
    {
        var windows = Path.Combine(settings.DotclDirectory, WindowsRuntimeDirectory);
        string[] required =
        [
            Path.Combine(settings.DotclDirectory, EntryAssembly), Path.Combine(settings.DotclDirectory, RuntimeSupportAssemblyName), Path.Combine(settings.DotclDirectory, RuntimeDependenciesName), Path.Combine(settings.DotclDirectory, RuntimeConfigName), Path.Combine(settings.DotclDirectory, LicenseName), settings.DotclRuntimePath, settings.DotclCorePath,
            Path.Combine(windows, EntryAssembly), Path.Combine(windows, RuntimeSupportAssemblyName), Path.Combine(windows, RuntimeDependenciesName), Path.Combine(windows, RuntimeConfigName), Path.Combine(windows, CoreName)
        ];
        foreach (var path in required)
        {
            if (!File.Exists(path))
                throw new InvalidOperationException($"The pinned DotCL runtime asset '{Path.GetFileName(path)}' is unavailable.");
        }
    }

    private static void ValidateResponse(BuildRequest request, LispCompilerResponse response, WorkspaceSnapshot snapshot)
    {
        var problem = response.CompilerProcessId <= 0 ? "returned an invalid process identity"
            : request.Target == BuildTarget.Artifact && response.CompilationSucceeded && response.EmitSucceeded && response.Fasl.Length == 0 ? "omitted a successful FASL"
            : (!response.CompilationSucceeded || !response.EmitSucceeded) && response.Fasl.Length != 0 ? "returned a FASL for a failed build"
            : response.Diagnostics.Any(diagnostic => diagnostic.WorkspaceRevision != snapshot.Revision || diagnostic.SelectionRevision != snapshot.SelectionRevision) ? "returned diagnostics for another workspace revision"
            : null;
        if (problem is not null)
            throw new LanguageWorkerRequestException("compiler-sandbox-protocol-error", $"The Lisp compiler sandbox {problem}.", StatusCodes.Status503ServiceUnavailable);
    }

    private byte[] ReadAsset(string relativePath)
    {
        var path = Path.Combine(settings.DotclDirectory, relativePath);
        return File.Exists(path) ? File.ReadAllBytes(path) : throw new LanguageWorkerRequestException("compiler-failure", "The DotCL compiler runtime is unavailable.", StatusCodes.Status503ServiceUnavailable);
    }
}
