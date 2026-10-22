using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.CppCli;

/// <summary>The fixed MSVC C++/CLI compiler (<c>Worker:CompilerPath</c>), which only the sandboxed child runs.</summary>
public sealed record CppCliSettings(string CompilerPath)
{
    public static CppCliSettings FromConfiguration(IConfiguration configuration) =>
        new(WorkerConfiguration.AbsolutePath(WorkerConfiguration.Section(configuration)["CompilerPath"], "/opt/msvc/bin/x64/cl", "Worker:CompilerPath"));
}

/// <summary>The Supervisor compiler sandbox the worker sends builds to (<c>Worker:CompilerSandbox</c>, <c>Worker:BuildProcess</c>).</summary>
public sealed record CppCliSandboxSettings(Uri BaseAddress, CompilerProcessIsolationOptions BuildProcess)
{
    public static CppCliSandboxSettings FromConfiguration(IConfiguration configuration)
    {
        var sandbox = WorkerConfiguration.Section(configuration).GetSection("CompilerSandbox");
        if (!string.Equals(sandbox["Id"], CppCliToolchain.ToolchainId, StringComparison.Ordinal))
            throw new InvalidOperationException($"Worker:CompilerSandbox:Id must be '{CppCliToolchain.ToolchainId}'.");
        var address = Uri.TryCreate(sandbox["BaseAddress"], UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : throw new InvalidOperationException("Worker:CompilerSandbox:BaseAddress must be an absolute HTTP URI.");
        return new(address, WorkerConfiguration.BuildProcess(configuration));
    }
}

/// <summary>The sandboxed child's answer: whether cl succeeded, its diagnostics and, on success, the executable.</summary>
public sealed record CppCliCompilerResponse(bool Succeeded, IReadOnlyList<Diagnostic> Diagnostics, byte[] Image);

/// <summary>
/// Compiles one C++/CLI source file with <c>cl /clr</c> into an x64 mixed-mode .NET Framework 4.8 executable. cl runs in the
/// Supervisor's compiler sandbox (<see cref="CppCliCompilerChild"/>), a one-shot container without the worker's secrets.
/// </summary>
public sealed partial class CppCliToolchain(ICompilerProcessRunner sandbox, LanguageWorkerCapabilityManifest manifest) : ICompilerToolchain
{
    public const string ToolchainId = "msvc-cppcli-netfx48";
    public const string ReferenceSetId = "netfx48-ref";
    public const string ArtifactFormat = "dotnet-framework-mixed-pe-v1";
    public const string TargetFramework = "net48";
    public const string FrameworkVersion = "4.8";
    public const string AssemblyName = "SharpLabNext.User";
    public const string OutputFileName = AssemblyName + ".exe";
    private const string ObjectPath = "output/" + AssemblyName + ".obj";
    internal const string OutputPath = "output/" + OutputFileName;

    // The Framework 4.8 reference assemblies ship inside the C++/CLI toolchain image.
    public static ReferenceSetInfo ReferenceSet { get; } = new(ReferenceSetId, TargetFramework, FrameworkVersion);

    public static CompilerProcessLimits DefaultLimits { get; } = CompilerProcessLimits.Default with { MaximumProcessWorkingSetBytes = 1024L * 1024 * 1024 };

    public static CompilerChildOptions ChildOptions { get; } = new("C++/CLI", "sandbox");

    public static ExternalCompilerOptions CompilerOptions(CppCliSettings settings) => new("C++/CLI", "msvc-cl", "CPPCLI9999", LocatedDiagnosticRegex(), LocationlessDiagnosticRegex())
    {
        RequiredFiles = [settings.CompilerPath],
        // Wine's CryptoAPI makes cl report C1121 next to real errors; only keep it when it is the only error.
        AdjustDiagnostics = static diagnostics =>
        {
            if (diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error && diagnostic.Code != "C1121"))
                diagnostics.RemoveAll(static diagnostic => diagnostic.Code == "C1121" && diagnostic.Message.Contains("CryptoAPI failed", StringComparison.OrdinalIgnoreCase));
        }
    };

    internal static WorkspacePolicy Policy { get; } = new("C++/CLI", [".cpp"], SingleFile: true, [BuildOutputKind.Console])
    {
        ValidateSource = static file => CppCliSourceDirectives.ValidateCompilerFileAccess(file.Text)
    };

    public WorkspacePolicy WorkspacePolicy => Policy;

    public async Task<CompileOutcome> CompileAsync(CompileContext context, CancellationToken cancellationToken)
    {
        var source = context.Workspace.SingleFile;
        var remaining = context.Request.DeadlineUtc - DateTimeOffset.UtcNow;
        var maximum = TimeSpan.FromMilliseconds(manifest.Limits.MaximumBuildMilliseconds);
        var compiled = await CompilerChildClient.RunAsync<BuildRequest, CppCliCompilerResponse>(sandbox, CppCliCompilerChild.ChildArgument, context.Request, remaining < maximum ? remaining : maximum, ChildOptions, cancellationToken).ConfigureAwait(false);
        ValidateResponse(compiled, context.Workspace.Snapshot);
        if (!compiled.Succeeded)
        {
            var linkFailed = compiled.Diagnostics.Any(static diagnostic => diagnostic.Code.StartsWith("LNK", StringComparison.OrdinalIgnoreCase));
            return new CompileOutcome(false, compiled.Diagnostics) { FailureOutcome = linkFailed ? BuildOutcome.EmitFailed : BuildOutcome.CompilationFailed };
        }

        var image = compiled.Image;
        ValidateMixedModePe(image);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["compiler"] = "msvc-cl",
            ["compilerVersion"] = context.Identity.CompilerVersion,
            ["deterministic"] = "true",
            ["mixedMode"] = "true",
            ["portablePdb"] = "false",
            ["sourceSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.Text)))
        };
        if (context.Identity.CompilerCommit is { } compilerCommit)
            metadata["compilerCommit"] = compilerCommit;
        var artifact = new LanguageArtifactDefinition(
            ArtifactFormat,
            AssemblyName,
            ReferenceSetId,
            TargetFramework,
            new ArtifactRuntimeRequirement("netfx-clr-wine", [new FrameworkRequirement(".NETFramework", FrameworkVersion)], "x64", []),
            [],
            context.Workspace.Options.OutputKind,
            OutputFileName,
            null,
            [new LanguageArtifactFile(ArtifactFileRoles.PrimaryAssembly, OutputFileName, image)],
            metadata);
        return new CompileOutcome(true, compiled.Diagnostics, artifact);
    }

    /// <summary>The cl job the child runs for a workspace the worker has validated.</summary>
    internal static ExternalCompilerJob CreateJob(CppCliSettings settings, ValidatedWorkspace workspace) =>
        new(workspace, [OutputPath], jobRoot => CreateCommand(settings, jobRoot, workspace.SingleFile.Path, ObjectPath, OutputPath, workspace.Options.Optimize));

    internal static ProcessStartInfo CreateCommand(CppCliSettings settings, string workingDirectory, string sourcePath, string objectPath, string outputPath, bool optimize)
    {
        ExternalCompilerCommand.RequireRelativePath(sourcePath, nameof(sourcePath));
        ExternalCompilerCommand.RequireRelativePath(objectPath, nameof(objectPath));
        ExternalCompilerCommand.RequireRelativePath(outputPath, nameof(outputPath));
        // Raw output: msvc-wine's msvctricks relay opens Unix FIFO paths through Wine, which the image's narrowed drives cannot reach.
        return ExternalCompilerCommand.Create(
            settings.CompilerPath,
            workingDirectory,
            ["PATH", "HOME", "WINEPREFIX", "DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR", "WINEDLLOVERRIDES"],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["WINEDEBUG"] = "-all", ["WINE_MSVC_RAW_STDOUT"] = "1", ["LANG"] = "C.UTF-8", ["LC_ALL"] = "C.UTF-8" },
            ["/nologo", "/EHa", "/clr", "/MD", optimize ? "/O2" : "/Od", "/utf-8", "/diagnostics:column", "/experimental:deterministic", sourcePath, $"/Fo{objectPath}", $"/Fe{outputPath}", "/link", "/Brepro"]);
    }

    private static void ValidateResponse(CppCliCompilerResponse response, WorkspaceSnapshot snapshot)
    {
        var problem = response.Succeeded && response.Image.Length == 0 ? "omitted the executable of a successful build"
            : !response.Succeeded && response.Image.Length != 0 ? "returned an executable for a failed build"
            : response.Diagnostics.Any(diagnostic => diagnostic.WorkspaceRevision != snapshot.Revision || diagnostic.SelectionRevision != snapshot.SelectionRevision) ? "returned diagnostics for another workspace revision"
            : null;
        if (problem is not null)
            throw new LanguageWorkerRequestException("compiler-sandbox-protocol-error", $"The C++/CLI compiler sandbox {problem}.", StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>The compiler output must be an x64 mixed-mode (not IL-only) CLR assembly.</summary>
    internal static void ValidateMixedModePe(byte[] image)
    {
        try
        {
            using var peReader = new PEReader(new MemoryStream(image, writable: false));
            var headers = peReader.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader?.Magic != PEMagic.PE32Plus || headers.CorHeader is null || !peReader.HasMetadata || !peReader.GetMetadataReader().IsAssembly || (headers.CorHeader.Flags & CorFlags.ILOnly) != 0)
                throw new BadImageFormatException("The image is not an x64 mixed-mode CLR assembly.");
        }
        catch (BadImageFormatException exception)
        {
            throw new LanguageWorkerRequestException("compiler-invalid-output", "The C++/CLI compiler returned an invalid x64 mixed-mode PE.", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }

    [GeneratedRegex("^(?<path>.+)\\((?<line>[0-9]+)(?:,(?<column>[0-9]+))?\\):\\s*(?<severity>fatal error|error|warning)\\s+(?<code>[A-Z]+[0-9]+):\\s*(?<message>.+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LocatedDiagnosticRegex();

    [GeneratedRegex("^(?:(?:LINK|cl|[^:]+)\\s*:\\s*)?(?<severity>fatal error|error|warning)\\s+(?<code>[A-Z]+[0-9]+):\\s*(?<message>.+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LocationlessDiagnosticRegex();
}
