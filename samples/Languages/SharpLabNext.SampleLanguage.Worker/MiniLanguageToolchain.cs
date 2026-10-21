using System.Text;
using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.SampleLanguage.Worker;

/// <summary>
/// The language-specific part of the sample worker: which workspaces MiniLang accepts and how it compiles one into CIL text.
/// The SDK's compiler build service owns everything else (deadline, validation, identity, results, envelope, telemetry).
/// </summary>
public sealed class MiniLanguageToolchain : ICompilerToolchain
{
    /// <summary>The compiler is part of this sample, so its version is fixed by the build.</summary>
    public static ToolchainCompiler Compiler { get; } = new(MiniLanguageCompiler.Version, null);

    internal static WorkspacePolicy Policy { get; } = new("MiniLang", [".mini"], SingleFile: false, [BuildOutputKind.Console, BuildOutputKind.Library]);

    public WorkspacePolicy WorkspacePolicy => Policy;

    public Task<CompileOutcome> CompileAsync(CompileContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = context.Request;
        var options = context.Workspace.Options;
        var compilation = MiniLanguageCompiler.Compile(request.Workspace with { BuildOptions = options });
        if (!compilation.Succeeded)
            return Task.FromResult(new CompileOutcome(false, compilation.Diagnostics));

        var targetFramework = request.ReferenceSetId switch
        {
            "net10-ref" => "net10.0",
            "net11-preview-ref" => "net11.0",
            _ => throw new LanguageWorkerRequestException("unsupported-reference-set", "MiniLang only supports the declared .NET reference sets.")
        };
        var artifact = new LanguageArtifactDefinition(
            MiniLanguageCompiler.ArtifactFormat,
            "MiniLanguageProgram",
            request.ReferenceSetId,
            targetFramework,
            new ArtifactRuntimeRequirement("none", [], "any", []),
            ["cil.ecma-335"],
            options.OutputKind,
            MiniLanguageCompiler.GeneratedFileName,
            options.OutputKind == BuildOutputKind.Console ? "Program::Main" : null,
            [new LanguageArtifactFile("generated-il", MiniLanguageCompiler.GeneratedFileName, Encoding.UTF8.GetBytes(compilation.GeneratedCil!))],
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["sourceLanguage"] = MiniLanguageCompiler.LanguageId,
                ["intermediateKind"] = MiniLanguageCompiler.ArtifactFormat
            });
        return Task.FromResult(new CompileOutcome(true, compilation.Diagnostics, artifact));
    }
}
