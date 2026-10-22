using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.CppCli.Tests;

internal static class CppCliTestSettings
{
    public const string CompilerVersion = "19.51.36248";
    public const string LanguageId = "cppcli";
    public const string ToolchainId = "msvc-cppcli-netfx48";
    public const string OutputPath = "output/" + CppCliToolchain.OutputFileName;

    public static string RepositoryRoot { get; } = FindRepositoryRoot();

    public static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "SharpLabNext-CppCliTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "cl"), "test compiler marker");
        return root;
    }

    public static CppCliSettings CreateSettings(string root) => new(Path.Combine(root, "cl"));

    public static CompilerWorkerIdentity Identity { get; } = new("test-release", CompilerVersion, null, $"sha256:{new string('a', 64)}");

    public static CompilerBuildService CreateService(string root, IExternalCompiler compiler) =>
        new(new CppCliToolchain(CreateSandbox(root, compiler), LoadManifest()), Identity, LoadManifest(), NoLanguageWorkerBuildTelemetry.Instance);

    public static ICompilerProcessRunner CreateSandbox(string root, IExternalCompiler compiler) => new InProcessCompilerSandbox(new CppCliCompiler(compiler, CreateSettings(root), Identity));

    public static LanguageWorkerCapabilityManifest LoadManifest() =>
        LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(RepositoryRoot, "src", "Workers", "CppCli", "SharpLabNext.Worker.CppCli", "language-worker.json"));

    public static BuildRequest CreateRequest(BuildTarget target, string source = "using namespace System; int main() { Console::WriteLine(42); return 0; }")
    {
        var options = new BuildOptions(BuildConfiguration.Release, Optimize: true, BuildOutputKind.Console, AllowUnsafe: false, EmitPortablePdb: false, NullableContextMode.Disable, LanguageVersion: CompilerVersion);
        var workspace = new WorkspaceSnapshot(ContractSchemaVersions.WorkspaceSnapshot, 7, 3, LanguageId, [new WorkspaceFile("Program.cpp", 1, source)], "Program.cpp", ["Program.cpp"], CppCliToolchain.ReferenceSetId, options);
        return new BuildRequest($"request-{Guid.NewGuid():N}", $"idempotency-{Guid.NewGuid():N}", "pipeline-cppcli-test", ToolchainId, CppCliToolchain.ReferenceSetId, workspace, DateTimeOffset.UtcNow.AddSeconds(30), options, target);
    }

    public static byte[] CreateMixedModePe()
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(CppCliToolchain.OutputFileName), metadata.GetOrAddGuid(Guid.Parse("318d0bae-3e4e-4d6c-9316-df9f365d9112")), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(CppCliToolchain.AssemblyName), new Version(1, 0, 0, 0), default, default, (AssemblyFlags)0, AssemblyHashAlgorithm.Sha256);
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));

        var peBuilder = new ManagedPEBuilder(new PEHeaderBuilder(machine: Machine.Amd64, imageCharacteristics: Characteristics.ExecutableImage | Characteristics.LargeAddressAware, subsystem: Subsystem.WindowsCui), new MetadataRootBuilder(metadata), new BlobBuilder(), flags: (CorFlags)0);
        var image = new BlobBuilder();
        peBuilder.Serialize(image);
        return image.ToArray();
    }

    public static void DeleteRoot(string root)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < 9)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SharpLabNext.slnx")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new InvalidOperationException("The SharpLabNext repository root could not be located.");
    }
}

/// <summary>Runs the sandboxed child in process, through the same request and response protocol as the Supervisor sandbox.</summary>
internal sealed class InProcessCompilerSandbox(CppCliCompiler compiler) : ICompilerProcessRunner
{
    public async Task<TResponse> RunAsync<TRequest, TResponse>(string childArgument, TRequest request, TimeSpan timeout, CancellationToken cancellationToken) where TRequest : class where TResponse : class
    {
        Assert.Equal(CppCliCompilerChild.ChildArgument, childArgument);
        var limits = CompilerProcessIsolationOptions.Default;
        using var input = new MemoryStream(CompilerChildProtocol.SerializeRequest(request), writable: false);
        using var output = new MemoryStream();
        await CompilerChildHost.RunAsync<BuildRequest, CppCliCompilerResponse>(input, output, limits, "C++/CLI", compiler.CompileAsync);
        var envelope = CompilerChildProtocol.DeserializeResponse<TResponse>(output.ToArray());
        if (envelope.Failure is { } failure)
            throw new CompilerChildReportedException(failure.Kind, failure.PublicMessage, failure.Code, failure.StatusCode);
        return envelope.Result!;
    }
}

internal sealed class FakeExternalCompiler(ExternalCompilerResult result) : IExternalCompiler
{
    public int CallCount { get; private set; }

    public static ExternalCompilerResult Succeeded(byte[] image) => new(true, [], new Dictionary<string, byte[]>(StringComparer.Ordinal) { [CppCliTestSettings.OutputPath] = image });

    public static ExternalCompilerResult Failed(params Diagnostic[] diagnostics) => new(false, diagnostics, new Dictionary<string, byte[]>());

    public Task<ExternalCompilerResult> CompileAsync(ExternalCompilerJob job, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CallCount++;
        return Task.FromResult(result);
    }
}
