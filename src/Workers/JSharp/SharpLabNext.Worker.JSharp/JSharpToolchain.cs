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

namespace SharpLabNext.Worker.JSharp;

/// <summary>The operator-supplied J# compiler: <c>vjc.exe</c> started through Wine (<c>Worker:CompilerHostPath</c>, <c>Worker:CompilerPath</c>).</summary>
public sealed record JSharpSettings(string CompilerHostPath, string CompilerPath)
{
    public static JSharpSettings FromConfiguration(IConfiguration configuration)
    {
        var section = WorkerConfiguration.Section(configuration);
        return new JSharpSettings(
            WorkerConfiguration.AbsolutePath(section["CompilerHostPath"], "/usr/bin/wine-stable", "Worker:CompilerHostPath"),
            WorkerConfiguration.AbsolutePath(section["CompilerPath"], "/opt/sharplabnext/jsharp20/vjc.exe", "Worker:CompilerPath"));
    }
}

/// <summary>Compiles one J# source file into an x64 CLR 2.0 console executable for the dedicated J# runtime.</summary>
public sealed partial class JSharpToolchain(IExternalCompiler compiler, JSharpSettings settings) : ICompilerToolchain
{
    public const string ReferenceSetId = "jsharp20-ref";
    public const string ArtifactFormat = "dotnet-framework-managed-pe-v1";
    public const string TargetFramework = "net20";
    public const string FrameworkVersion = "2.0";
    public const string RuntimeFeatureTag = "runtime.jsharp20-wine";
    public const string AssemblyName = "SharpLabNext.User";
    public const string OutputFileName = AssemblyName + ".exe";
    private const string OutputPath = "output/" + OutputFileName;

    // The J# 2.0 reference assemblies ship inside the J# toolchain image.
    public static ReferenceSetInfo ReferenceSet { get; } = new(ReferenceSetId, TargetFramework, FrameworkVersion);

    public static ExternalCompilerOptions CompilerOptions(JSharpSettings settings) => new("J#", "vjc", "VJC9999", LocatedDiagnosticRegex(), LocationlessDiagnosticRegex()) { RequiredFiles = [settings.CompilerHostPath, settings.CompilerPath] };

    internal static WorkspacePolicy Policy { get; } = new("J#", [".jsl"], SingleFile: true, [BuildOutputKind.Console]) { AllowsPortablePdb = false };

    public WorkspacePolicy WorkspacePolicy => Policy;

    public async Task<CompileOutcome> CompileAsync(CompileContext context, CancellationToken cancellationToken)
    {
        var source = context.Workspace.SingleFile;
        var job = new ExternalCompilerJob(context.Workspace, [OutputPath], jobRoot => CreateCommand(settings, jobRoot, source.Path, OutputPath, context.Workspace.Options.Optimize));
        var compiled = await compiler.CompileAsync(job, cancellationToken).ConfigureAwait(false);
        if (!compiled.Succeeded)
            return new CompileOutcome(false, compiled.Diagnostics);

        var image = compiled.Outputs[OutputPath];
        var inspection = InspectManagedClr2Pe(image);
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["compiler"] = "vjc",
            ["compilerVersion"] = context.Identity.CompilerVersion,
            ["deterministic"] = "false",
            ["portablePdb"] = "false",
            ["clrMetadataVersion"] = inspection.MetadataVersion,
            ["sourceSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source.Text)))
        };
        if (context.Identity.CompilerCommit is { } compilerCommit)
            metadata["compilerCommit"] = compilerCommit;
        var artifact = new LanguageArtifactDefinition(
            ArtifactFormat,
            AssemblyName,
            ReferenceSetId,
            TargetFramework,
            new ArtifactRuntimeRequirement("netfx-clr-wine", [new FrameworkRequirement(".NETFramework", FrameworkVersion)], "x64", [RuntimeFeatureTag]),
            [],
            context.Workspace.Options.OutputKind,
            OutputFileName,
            inspection.EntryPoint,
            [new LanguageArtifactFile(ArtifactFileRoles.PrimaryAssembly, OutputFileName, image)],
            metadata);
        return new CompileOutcome(true, compiled.Diagnostics, artifact);
    }

    internal static ProcessStartInfo CreateCommand(JSharpSettings settings, string workingDirectory, string sourcePath, string outputPath, bool optimize)
    {
        ExternalCompilerCommand.RequireRelativePath(sourcePath, nameof(sourcePath));
        ExternalCompilerCommand.RequireRelativePath(outputPath, nameof(outputPath));
        return ExternalCompilerCommand.Create(
            settings.CompilerHostPath,
            workingDirectory,
            ["PATH", "HOME", "DISPLAY", "XAUTHORITY", "XDG_RUNTIME_DIR", "WINEDLLOVERRIDES"],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["WINEPREFIX"] = "/opt/wine-jsharp20", ["WINEARCH"] = "win64", ["WINEDEBUG"] = "-all", ["LANG"] = "C.UTF-8", ["LC_ALL"] = "C.UTF-8" },
            [settings.CompilerPath, "/nologo", "/target:exe", "/platform:x64", "/utf8output", "/warn:4", optimize ? "/optimize+" : "/optimize-", $"/out:{outputPath}", sourcePath]);
    }

    /// <summary>The compiler output must be an x64 IL-only CLR 2.0 executable with a managed entry point (the J# runtime contract).</summary>
    internal static JSharpPeInspection InspectManagedClr2Pe(byte[] image)
    {
        try
        {
            using var peReader = new PEReader(new MemoryStream(image, writable: false));
            var headers = peReader.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader?.Magic != PEMagic.PE32Plus || headers.CorHeader is null || (headers.CorHeader.Flags & CorFlags.ILOnly) == 0 || (headers.CorHeader.Flags & CorFlags.NativeEntryPoint) != 0 || (headers.CorHeader.Flags & CorFlags.Requires32Bit) != 0 || (headers.CorHeader.Flags & CorFlags.Prefers32Bit) != 0 || !peReader.HasMetadata)
                throw new BadImageFormatException("The image is not an x64 IL-only CLR assembly.");

            var metadata = peReader.GetMetadataReader();
            if (!metadata.IsAssembly || !StringComparer.Ordinal.Equals(metadata.MetadataVersion, "v2.0.50727"))
                throw new BadImageFormatException("The image does not target the CLR 2.0 metadata contract.");
            var entryPointToken = headers.CorHeader.EntryPointTokenOrRelativeVirtualAddress;
            if (entryPointToken == 0)
                throw new BadImageFormatException("The J# console executable has no managed entry point.");
            var handle = MetadataTokens.EntityHandle(entryPointToken);
            if (handle.Kind != HandleKind.MethodDefinition)
                throw new BadImageFormatException("The J# entry point is not a method definition.");
            var method = metadata.GetMethodDefinition((MethodDefinitionHandle)handle);
            var declaringType = metadata.GetTypeDefinition(method.GetDeclaringType());
            var typeName = metadata.GetString(declaringType.Name);
            var typeNamespace = metadata.GetString(declaringType.Namespace);
            var methodName = metadata.GetString(method.Name);
            var entryPoint = string.IsNullOrEmpty(typeNamespace) ? $"{typeName}::{methodName}" : $"{typeNamespace}.{typeName}::{methodName}";
            return new JSharpPeInspection(metadata.MetadataVersion, entryPoint);
        }
        catch (BadImageFormatException exception)
        {
            throw new LanguageWorkerRequestException("compiler-invalid-output", "The J# compiler returned an invalid x64 CLR 2.0 managed executable.", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }

    [GeneratedRegex("^(?<path>.+)\\((?<line>[0-9]+)(?:,(?<column>[0-9]+))?\\)\\s*:\\s*(?<severity>fatal error|error|warning)\\s+(?<code>[A-Z]+[0-9]+)\\s*:\\s*(?<message>.+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LocatedDiagnosticRegex();

    [GeneratedRegex("^(?:(?:vjc|[^:]+)\\s*:\\s*)?(?<severity>fatal error|error|warning)\\s+(?<code>[A-Z]+[0-9]+)\\s*:\\s*(?<message>.+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LocationlessDiagnosticRegex();
}

internal sealed record JSharpPeInspection(string MetadataVersion, string EntryPoint);
