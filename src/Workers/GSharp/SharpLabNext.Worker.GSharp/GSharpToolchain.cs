using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.GSharp;

/// <summary>
/// The pinned G# compiler and language server of one toolchain (<c>Worker:Toolchains:&lt;id&gt;:*AssemblyPath</c>). By default
/// they are where the image installs the pinned version: <c>/opt/gsharp/&lt;CompilerVersion&gt;/{compiler,language-server}</c>.
/// </summary>
public sealed record GSharpToolchainPaths(string CompilerAssemblyPath, string LanguageServerAssemblyPath);

/// <summary>The .NET host that runs the G# tools and their per-toolchain paths.</summary>
public sealed record GSharpSettings(string DotNetHostPath, IReadOnlyDictionary<string, GSharpToolchainPaths> Toolchains)
{
    public static GSharpSettings FromConfiguration(IConfiguration configuration)
    {
        var section = WorkerConfiguration.Section(configuration);
        var toolchains = section.GetSection("Toolchains").GetChildren().ToDictionary(
            static item => item.Key,
            static item =>
            {
                var installed = item["CompilerVersion"] is { Length: > 0 } version ? $"/opt/gsharp/{version}" : null;
                return new GSharpToolchainPaths(
                    Required(item["CompilerAssemblyPath"] ?? (installed is null ? null : $"{installed}/compiler/gsc.dll"), $"Worker:Toolchains:{item.Key}:CompilerAssemblyPath"),
                    Required(item["LanguageServerAssemblyPath"] ?? (installed is null ? null : $"{installed}/language-server/GSharp.LanguageServer.dll"), $"Worker:Toolchains:{item.Key}:LanguageServerAssemblyPath"));
            },
            StringComparer.Ordinal);
        if (toolchains.Count == 0)
            throw new InvalidOperationException("At least one G# toolchain profile must be configured.");
        return new GSharpSettings(section["DotNetHostPath"] ?? Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet", toolchains);
    }

    public GSharpToolchainPaths Paths(string toolchainId) =>
        Toolchains.TryGetValue(toolchainId, out var paths) ? paths : throw new InvalidOperationException($"G# toolchain profile '{toolchainId}' is not configured.");

    /// <summary>A G# tool process that sees only the .NET host variables and keeps its home and temporary files in <paramref name="workingDirectory"/>.</summary>
    internal ProcessStartInfo CreateProcess(string assemblyPath, string workingDirectory, IEnumerable<string> arguments) => ExternalCompilerCommand.Create(
        DotNetHostPath,
        workingDirectory,
        ["PATH", "SystemRoot", "WINDIR", "DOTNET_ROOT", "DOTNET_ROOT_X64"],
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_EnableDiagnostics"] = "0",
            ["COMPlus_EnableDiagnostics"] = "0",
            ["LANG"] = "C.UTF-8",
            ["LC_ALL"] = "C.UTF-8",
            ["HOME"] = workingDirectory,
            ["TMP"] = workingDirectory,
            ["TEMP"] = workingDirectory,
            ["TMPDIR"] = workingDirectory
        },
        [assemblyPath, .. arguments]);

    private static string Required(string? value, string key) =>
        !string.IsNullOrWhiteSpace(value) ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(value)) : throw new InvalidOperationException($"Configuration value '{key}' is required.");
}

/// <summary>Compiles a G# workspace with the selected pinned <c>gsc</c> into a CoreCLR managed PE with a Portable PDB.</summary>
public sealed partial class GSharpToolchain(IExternalCompiler compiler, GSharpSettings settings, ReferenceSetCatalog referenceSets) : ICompilerToolchain
{
    public const string LanguageId = "gsharp";
    public const string ToolchainId = "gsharp-stable";
    public const string LegacyToolchainId = "gsharp-legacy-0.3.8";
    public const string ArtifactFormat = "dotnet-managed-pe-v1";
    public const string AssemblyName = "SharpLabNext.User";
    private const string PePath = "output/" + AssemblyName + ".dll";
    private const string PdbPath = "output/" + AssemblyName + ".pdb";

    public static CompilerProcessLimits DefaultLimits { get; } = CompilerProcessLimits.Default with { MaximumDiagnostics = 1000 };

    public static ExternalCompilerOptions CompilerOptions { get; } = new("G#", "gsc", "GS9999", LocatedDiagnosticRegex(), LocationlessDiagnosticRegex());

    internal static WorkspacePolicy Policy { get; } = new("G#", [".gs"], SingleFile: false, [BuildOutputKind.Auto, BuildOutputKind.Console, BuildOutputKind.Library])
    {
        // G# accepts its feature version (major.minor) or the exact compiler version, not "latest".
        AcceptsLanguageVersion = static (languageVersion, compilerVersion) => languageVersion is "default" || languageVersion == FeatureVersion(compilerVersion) || languageVersion == compilerVersion
    };

    public WorkspacePolicy WorkspacePolicy => Policy;

    public async Task<CompileOutcome> CompileAsync(CompileContext context, CancellationToken cancellationToken)
    {
        var paths = settings.Paths(context.Request.ToolchainId);
        if (!File.Exists(paths.CompilerAssemblyPath))
            throw new LanguageWorkerRequestException("compiler-unavailable", "The fixed G# compiler is unavailable.", StatusCodes.Status503ServiceUnavailable);
        var referenceSet = referenceSets.Get(context.Request.ReferenceSetId);
        var workspace = context.Workspace;
        var job = new ExternalCompilerJob(workspace, [PePath, PdbPath], jobRoot => settings.CreateProcess(paths.CompilerAssemblyPath, jobRoot,
        [
            .. workspace.Files.Select(file => Path.Combine(jobRoot, file.Path.Replace('/', Path.DirectorySeparatorChar))),
            $"/out:{Path.Combine(jobRoot, PePath)}",
            $"/pdb:{Path.Combine(jobRoot, PdbPath)}",
            "/debug:portable",
            "/deterministic+",
            "/nowarn:GS9100",
            $"/assemblyname:{AssemblyName}",
            workspace.Options.OutputKind == BuildOutputKind.Library ? "/target:library" : "/target:exe",
            $"/targetframework:{referenceSet.Set.TargetFramework}",
            .. referenceSet.AssemblyPaths.Select(static path => $"/r:{path}")
        ]));
        var compiled = await compiler.CompileAsync(job, cancellationToken).ConfigureAwait(false);
        if (!compiled.Succeeded)
            return new CompileOutcome(false, compiled.Diagnostics) { FailureOutcome = compiled.Diagnostics.Any(static diagnostic => diagnostic.Code is "GS9998" or "GS9999") ? BuildOutcome.EmitFailed : BuildOutcome.CompilationFailed };

        var (pe, pdb) = (compiled.Outputs[PePath], compiled.Outputs[PdbPath]);
        ValidatePortablePdb(pdb);
        var emittedEntryPoint = InspectPe(pe);
        if (workspace.Options.OutputKind == BuildOutputKind.Console && emittedEntryPoint is null)
            return new CompileOutcome(false, [.. compiled.Diagnostics, new Diagnostic("gsc", "GS9999", DiagnosticSeverity.Error, "A console output requires a managed entry point. Add a func Main(...) or use a top-level statement.", null, null, [], [], workspace.Snapshot.Revision, workspace.Snapshot.SelectionRevision)]);

        // Auto builds a console program when the compiler emitted an entry point and a library otherwise.
        var (outputKind, entryPoint) = workspace.Options.OutputKind switch
        {
            BuildOutputKind.Auto => emittedEntryPoint is null ? (BuildOutputKind.Library, null) : (BuildOutputKind.Console, emittedEntryPoint),
            BuildOutputKind.Library => (BuildOutputKind.Library, (string?)null),
            _ => (BuildOutputKind.Console, emittedEntryPoint)
        };
        var sourceOrder = string.Join('\n', workspace.Files.Select(static file => file.Path));
        var artifact = new LanguageArtifactDefinition(
            ArtifactFormat,
            AssemblyName,
            referenceSet.Set.Id,
            referenceSet.Set.TargetFramework,
            new ArtifactRuntimeRequirement("coreclr", [new FrameworkRequirement("Microsoft.NETCore.App", referenceSet.Set.Version)], "anycpu", []),
            [],
            outputKind,
            $"{AssemblyName}.dll",
            entryPoint,
            [new LanguageArtifactFile(ArtifactFileRoles.PrimaryAssembly, $"{AssemblyName}.dll", pe), new LanguageArtifactFile("portable-pdb", $"{AssemblyName}.pdb", pdb)],
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["compiler"] = "gsc",
                ["compilerVersion"] = context.Identity.CompilerVersion,
                ["compilerCommit"] = context.Identity.CompilerCommit ?? string.Empty,
                ["portablePdb"] = "true",
                ["optimizationControl"] = "compiler-default",
                ["requestedOptimize"] = workspace.Options.Optimize ? "true" : "false",
                ["sourceOrderSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceOrder)))
            });
        return new CompileOutcome(true, compiled.Diagnostics, artifact);
    }

    /// <summary>The G# feature version (major.minor) of a semantic compiler version.</summary>
    internal static string FeatureVersion(string compilerVersion) => SemanticVersionPattern().IsMatch(compilerVersion)
        ? compilerVersion[..compilerVersion.IndexOf('.', compilerVersion.IndexOf('.') + 1)]
        : throw new InvalidOperationException($"G# compiler version '{compilerVersion}' must be a semantic version.");

    /// <summary>Every pinned G# toolchain needs a semantic compiler version and an exact commit.</summary>
    internal static void ValidatePins(CompilerWorkerIdentity identity, IEnumerable<string> toolchainIds)
    {
        foreach (var toolchainId in toolchainIds)
        {
            var compiler = identity.CompilerFor(toolchainId);
            if (!SemanticVersionPattern().IsMatch(compiler.Version))
                throw new InvalidOperationException($"Configuration value 'Worker:Toolchains:{toolchainId}:CompilerVersion' must be a semantic version.");
            if (compiler.Commit is null)
                throw new InvalidOperationException($"Configuration value 'Worker:Toolchains:{toolchainId}:CompilerCommit' must be a 40-character Git commit.");
        }
    }

    private static void ValidatePortablePdb(byte[] image)
    {
        try
        {
            using var provider = MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(image, writable: false));
            _ = provider.GetMetadataReader().Documents.Count;
        }
        catch (BadImageFormatException exception)
        {
            throw new LanguageWorkerRequestException("compiler-invalid-output", "The G# compiler returned an invalid Portable PDB.", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }

    private static string? InspectPe(byte[] image)
    {
        try
        {
            using var peReader = new PEReader(new MemoryStream(image, writable: false));
            if (!peReader.HasMetadata)
                throw new BadImageFormatException("The G# output has no managed metadata.");
            var metadata = peReader.GetMetadataReader();
            if (!metadata.IsAssembly)
                throw new BadImageFormatException("The G# output is not an assembly.");
            var corHeader = peReader.PEHeaders.CorHeader ?? throw new BadImageFormatException("The G# output has no CLR header.");
            var token = corHeader.EntryPointTokenOrRelativeVirtualAddress;
            if (token == 0)
                return null;
            if ((corHeader.Flags & CorFlags.NativeEntryPoint) != 0)
                throw new BadImageFormatException("The G# output has a native entry point.");
            var handle = MetadataTokens.EntityHandle(token);
            if (handle.Kind != HandleKind.MethodDefinition)
                throw new BadImageFormatException("The G# entry point is not a method definition.");
            var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
            var type = metadata.GetTypeDefinition(method.GetDeclaringType());
            var typeName = metadata.GetString(type.Name);
            var typeNamespace = metadata.GetString(type.Namespace);
            var methodName = metadata.GetString(method.Name);
            return string.IsNullOrEmpty(typeNamespace) ? $"{typeName}::{methodName}" : $"{typeNamespace}.{typeName}::{methodName}";
        }
        catch (BadImageFormatException exception)
        {
            throw new LanguageWorkerRequestException("compiler-invalid-output", "The G# compiler returned an invalid managed PE.", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }

    [GeneratedRegex("^(?<path>.+)\\((?<line>[0-9]+),(?<column>[0-9]+),(?<endLine>[0-9]+),(?<endColumn>[0-9]+)\\): (?<severity>error|warning|info) (?<code>GS[0-9]{4}): (?<message>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex LocatedDiagnosticRegex();

    [GeneratedRegex("^(?:(?:gsc|[^:]+): )?(?<severity>error|warning|info) (?<code>GS[0-9]{4}): (?<message>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex LocationlessDiagnosticRegex();

    [GeneratedRegex("^(0|[1-9]\\d*)\\.(0|[1-9]\\d*)\\.(0|[1-9]\\d*)(?:-(?:0|[1-9]\\d*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)(?:\\.(?:0|[1-9]\\d*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\\+[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*)?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SemanticVersionPattern();
}

/// <summary>The pinned <c>GSharp.LanguageServer</c> of the session's toolchain.</summary>
public sealed class GSharpLanguageServer(GSharpSettings settings, CompilerWorkerIdentity identity) : IStdioLanguageServer
{
    public string DisplayName => "G#";

    public string ServerVersion(string toolchainId)
    {
        var compiler = identity.CompilerFor(toolchainId);
        return $"{compiler.Version}@{compiler.Commit}";
    }

    public void ValidateSession(OpenLanguageSessionRequest request)
    {
        if (!GSharpToolchain.Policy.OutputKinds.Contains(request.Workspace.BuildOptions.OutputKind))
            throw new LanguageWorkerRequestException("unsupported-option", "G# supports automatic, console, and library outputs only.");
    }

    public ProcessStartInfo CreateProcess(string toolchainId, string sessionRoot)
    {
        var paths = settings.Paths(toolchainId);
        if (!File.Exists(paths.LanguageServerAssemblyPath))
            throw new LanguageWorkerRequestException("language-server-unavailable", "The fixed G# language server is unavailable.", StatusCodes.Status503ServiceUnavailable);
        return settings.CreateProcess(paths.LanguageServerAssemblyPath, sessionRoot, []);
    }
}
