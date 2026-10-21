using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.PeachPie;

/// <summary>The compiler child limits and the PeachPie runtime support files published next to the worker.</summary>
public sealed record PeachPieSettings(CompilerProcessIsolationOptions BuildProcess, string WorkRoot, string RuntimeAssemblyPath, string LibraryAssemblyPath, string MonoUnixNativeLibraryPath)
{
    /// <param name="allowInProcess">Whether <c>Worker:BuildProcess:Enabled</c> may turn the compiler child off (local development).</param>
    public static PeachPieSettings FromConfiguration(IConfiguration configuration, bool allowInProcess)
    {
        var baseDirectory = AppContext.BaseDirectory;
        return new PeachPieSettings(
            WorkerConfiguration.BuildProcess(configuration, allowInProcess),
            Path.GetFullPath(Environment.ExpandEnvironmentVariables(WorkerConfiguration.Section(configuration)["WorkRoot"] ?? Path.Combine(Path.GetTempPath(), "SharpLabNext", "peachpie-worker"))),
            Path.GetFullPath(Path.Combine(baseDirectory, PeachPieToolchain.RuntimeAssemblyName)),
            Path.GetFullPath(Path.Combine(baseDirectory, PeachPieToolchain.LibraryAssemblyName)),
            Path.GetFullPath(Path.Combine(baseDirectory, "runtimes", PeachPieToolchain.NativeRuntimeIdentifier, "native", PeachPieToolchain.MonoUnixNativeLibraryName)));
    }
}

/// <summary>
/// Compiles PHP with the PeachPie compiler built into this worker (in an isolated child process), then packs the managed PE
/// with the PeachPie runtime support closure and the Mono.Unix native library.
/// </summary>
public sealed class PeachPieToolchain(PeachPieCompiler compiler, ICompilerProcessRunner childRunner, PeachPieSettings settings, ReferenceSetCatalog referenceSets, LanguageWorkerCapabilityManifest manifest) : ICompilerToolchain
{
    public const string LanguageId = "php";
    public const string ToolchainId = "peachpie-stable";
    public const string ArtifactFormat = "dotnet-managed-pe-v1";
    public const string AssemblyName = "SharpLabNext.User";
    public const string RuntimeAssemblyName = "Peachpie.Runtime.dll";
    public const string LibraryAssemblyName = "Peachpie.Library.dll";
    public const string NativeRuntimeIdentifier = "linux-x64";
    public const string MonoUnixNativeLibraryName = "libMono.Unix.so";
    public const string MonoUnixNativePackagePath = "runtimes/linux-x64/native/libMono.Unix.so";
    public const string MonoUnixNativeArtifactPath = MonoUnixNativeLibraryName;
    public const string MonoUnixNativeSha256 = "ce99f51103806110793e8ac8f24a9218589ad59d7cfdcf41a999bf6835f406b5";

    /// <summary>The PeachPie compiler package this worker is built with, as its compiler assembly reports it (<c>&lt;version&gt;+&lt;commit&gt;</c>).</summary>
    public static ToolchainCompiler Compiler { get; } = LoadedCompiler();

    private static ToolchainCompiler LoadedCompiler()
    {
        var version = typeof(Pchp.CodeAnalysis.PhpCompilation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? throw new InvalidOperationException("The PeachPie compiler assembly has no informational version.");
        var separator = version.IndexOf('+', StringComparison.Ordinal);
        return separator < 0 ? new ToolchainCompiler(version, null) : new ToolchainCompiler(version[..separator], version[(separator + 1)..]);
    }

    public static CompilerChildOptions ChildOptions { get; } = new("PeachPie", "process");

    internal static WorkspacePolicy Policy { get; } = new("PHP", [".php"], SingleFile: false, [BuildOutputKind.Console])
    {
        ValidateSource = static file =>
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(file.Path, PeachPieCompiler.BootstrapFileName))
                throw new LanguageWorkerRequestException("invalid-workspace", "The internal PeachPie bootstrap path is reserved.");
        },
        AcceptsLanguageVersion = static (languageVersion, _) => languageVersion is "default" or "latest" or "8.5"
    };

    public WorkspacePolicy WorkspacePolicy => Policy;

    public async Task<CompileOutcome> CompileAsync(CompileContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        var referenceSet = referenceSets.Get(request.ReferenceSetId);
        PeachPieCompilerResponse response;
        if (settings.BuildProcess.Enabled)
        {
            var remaining = request.DeadlineUtc - DateTimeOffset.UtcNow;
            var maximum = TimeSpan.FromMilliseconds(manifest.Limits.MaximumBuildMilliseconds);
            response = await CompilerChildClient.RunAsync<BuildRequest, PeachPieCompilerResponse>(childRunner, PeachPieCompilerChild.ChildArgument, request, remaining < maximum ? remaining : maximum, ChildOptions, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            response = await compiler.CompileAsync(request, cancellationToken).ConfigureAwait(false);
        }
        ValidateResponse(request, response);
        // Compile Check reports whether the source compiled; emitting the PE only matters for an artifact.
        if (request.Target == BuildTarget.CompileCheck)
            return new CompileOutcome(response.CompilationSucceeded, response.Diagnostics);
        if (!response.CompilationSucceeded || !response.EmitSucceeded)
            return new CompileOutcome(false, response.Diagnostics) { FailureOutcome = response.CompilationSucceeded ? BuildOutcome.EmitFailed : BuildOutcome.CompilationFailed };

        var entryPoint = InspectPe(response.PeImage);
        var remainingArtifactBytes = manifest.Limits.MaximumArtifactBytes - response.PeImage.Length;
        if (remainingArtifactBytes <= 0)
            throw PeachPieErrors.OutputLimit("The PeachPie runtime support closure exceeds the artifact limit.");
        var supportFiles = await PeachPieSupportAssemblyResolver.ResolveAsync(settings, referenceSet, remainingArtifactBytes, cancellationToken).ConfigureAwait(false);
        var files = new List<LanguageArtifactFile>(supportFiles.Count + 1) { new("primary-assembly", $"{AssemblyName}.dll", response.PeImage) };
        files.AddRange(supportFiles.Select(static file => new LanguageArtifactFile(file.Role, file.Path, file.Content)));
        var supportAssemblies = supportFiles.Where(static file => file.Role == "support-assembly").Select(static file => file.Path).ToArray();
        var nativeLibraries = supportFiles.Where(static file => file.Role == "native-library").Select(static file => file.Path).ToArray();
        var sourceOrder = string.Join('\n', context.Workspace.Files.Select(static file => file.Path));
        var artifact = new LanguageArtifactDefinition(
            ArtifactFormat,
            AssemblyName,
            referenceSet.Set.Id,
            referenceSet.Set.TargetFramework,
            new ArtifactRuntimeRequirement("coreclr", [new FrameworkRequirement("Microsoft.NETCore.App", referenceSet.Set.Version)], "x64", []),
            [],
            BuildOutputKind.Console,
            $"{AssemblyName}.dll",
            entryPoint,
            files,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["compiler"] = "PeachPie",
                ["compilerVersion"] = context.Identity.CompilerVersion,
                ["compilerCommit"] = context.Identity.CompilerCommit ?? string.Empty,
                ["phpLanguageVersion"] = "8.5",
                ["portablePdb"] = "false",
                ["entryScript"] = WorkspaceValidator.NormalizeRelativePath(context.Workspace.Snapshot.ActiveFile, "PHP"),
                ["bootstrap"] = "require-entry-then-return-zero-v1",
                ["supportAssemblyClosure"] = string.Join(',', supportAssemblies),
                ["nativeLibraryClosure"] = $"{NativeRuntimeIdentifier}:{string.Join(',', nativeLibraries)}",
                ["nativeLibrarySourcePath"] = MonoUnixNativePackagePath,
                ["sourceOrderSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceOrder)))
            });
        return new CompileOutcome(true, response.Diagnostics, artifact);
    }

    private static void ValidateResponse(BuildRequest request, PeachPieCompilerResponse response)
    {
        var problem = request.Target == BuildTarget.Artifact && response.CompilationSucceeded && response.EmitSucceeded && response.PeImage.Length == 0 ? "omitted a successful managed PE"
            : (!response.CompilationSucceeded || !response.EmitSucceeded) && response.PeImage.Length != 0 ? "returned a PE for a failed build"
            : response.Diagnostics.Any(diagnostic => diagnostic.WorkspaceRevision != request.Workspace.Revision || diagnostic.SelectionRevision != request.Workspace.SelectionRevision) ? "returned diagnostics for another workspace revision"
            : null;
        if (problem is not null)
            throw new LanguageWorkerRequestException("compiler-process-protocol-error", $"The PeachPie compiler process {problem}.", StatusCodes.Status503ServiceUnavailable);
    }

    private static string InspectPe(byte[] image)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata)
                throw new BadImageFormatException("The PeachPie output has no managed metadata.");
            var metadata = pe.GetMetadataReader();
            if (!metadata.IsAssembly)
                throw new BadImageFormatException("The PeachPie output is not an assembly.");
            var token = pe.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0;
            if (token == 0 || (pe.PEHeaders.CorHeader!.Flags & CorFlags.NativeEntryPoint) != 0)
                throw new BadImageFormatException("The PeachPie output has no managed entry point.");
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind != HandleKind.MethodDefinition)
                throw new BadImageFormatException("The PeachPie entry point is not a method definition.");
            var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
            var type = metadata.GetTypeDefinition(method.GetDeclaringType());
            var typeName = metadata.GetString(type.Name);
            var typeNamespace = metadata.GetString(type.Namespace);
            var methodName = metadata.GetString(method.Name);
            return string.IsNullOrEmpty(typeNamespace) ? $"{typeName}::{methodName}" : $"{typeNamespace}.{typeName}::{methodName}";
        }
        catch (BadImageFormatException exception)
        {
            throw new LanguageWorkerRequestException("compiler-invalid-output", "The PeachPie compiler returned an invalid managed PE.", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }
}

/// <summary>The worker errors PeachPie reports from its compiler and support closure.</summary>
internal static class PeachPieErrors
{
    public static LanguageWorkerRequestException CompilerFailure(string message, Exception? innerException = null) => new("compiler-failure", message, StatusCodes.Status503ServiceUnavailable, innerException);

    public static LanguageWorkerRequestException OutputLimit(string message) => new("artifact-too-large", message, StatusCodes.Status413PayloadTooLarge);
}
