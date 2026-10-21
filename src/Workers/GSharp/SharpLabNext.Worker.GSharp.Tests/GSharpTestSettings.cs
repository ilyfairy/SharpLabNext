using Microsoft.Extensions.Logging.Abstractions;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Testing;
using SharpLabNext.WorkerHost;
using System.Text.Json;

namespace SharpLabNext.Worker.GSharp.Tests;

internal static class GSharpTestSettings
{
    public static string RepositoryRoot { get; } = FindRepositoryRoot();

    public static string CompilerVersion => StableToolchain.CompilerVersion;

    public static string CompilerCommit => StableToolchain.CompilerCommit;

    public static string CompilerPath => StableToolchain.CompilerAssemblyPath;

    public static string LanguageServerPath => StableToolchain.LanguageServerAssemblyPath;

    public static GSharpTestToolchain StableToolchain { get; } = CreateToolchain(GSharpToolchain.ToolchainId);

    public static GSharpTestToolchain LegacyToolchain { get; } = CreateToolchain(GSharpToolchain.LegacyToolchainId);

    public static CompilerWorkerIdentity Identity { get; } = new("test-release", null, null, $"sha256:{new string('a', 64)}")
    {
        Toolchains = new Dictionary<string, ToolchainCompiler>(StringComparer.Ordinal)
        {
            [StableToolchain.ToolchainId] = new(StableToolchain.CompilerVersion, StableToolchain.CompilerCommit),
            [LegacyToolchain.ToolchainId] = new(LegacyToolchain.CompilerVersion, LegacyToolchain.CompilerCommit)
        }
    };

    public static string CreateRoot()
    {
        EnsureToolsExist();
        var root = Path.Combine(Path.GetTempPath(), "SharpLabNext-GSharpTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    public static GSharpSettings CreateSettings() => new(
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
        new Dictionary<string, GSharpToolchainPaths>(StringComparer.Ordinal)
        {
            [StableToolchain.ToolchainId] = new(StableToolchain.CompilerAssemblyPath, StableToolchain.LanguageServerAssemblyPath),
            [LegacyToolchain.ToolchainId] = new(LegacyToolchain.CompilerAssemblyPath, LegacyToolchain.LanguageServerAssemblyPath)
        });

    public static CompilerBuildService CreateBuildService(string root, out ExternalCompilerProcess compiler)
    {
        var manifest = LoadManifest();
        compiler = new ExternalCompilerProcess(GSharpToolchain.CompilerOptions, new ExternalCompilerSettings(Path.Combine(root, "work"), GSharpToolchain.DefaultLimits), manifest, NullLogger<ExternalCompilerProcess>.Instance);
        var referenceSets = new ReferenceSetCatalog([new ReferenceSet("net10-ref", "net10.0", TestReferenceSets.Net10.Version, TestReferenceSets.Net10.Path)]);
        return new CompilerBuildService(new GSharpToolchain(compiler, CreateSettings(), referenceSets), Identity, manifest, NoLanguageWorkerBuildTelemetry.Instance);
    }

    public static LanguageWorkerCapabilityManifest LoadManifest() =>
        LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(RepositoryRoot, "src", "Workers", "GSharp", "SharpLabNext.Worker.GSharp", "language-worker.json"));

    public static BuildRequest CreateRequest(BuildTarget target, string source, BuildOutputKind outputKind = BuildOutputKind.Console, string toolchainId = GSharpToolchain.ToolchainId) =>
        CreateRequest(target, [new WorkspaceFile("Program.gs", 1, source)], ["Program.gs"], outputKind, toolchainId);

    public static BuildRequest CreateRequest(BuildTarget target, IReadOnlyList<WorkspaceFile> files, IReadOnlyList<string> sourceOrder, BuildOutputKind outputKind = BuildOutputKind.Console, string toolchainId = GSharpToolchain.ToolchainId)
    {
        var toolchain = toolchainId == StableToolchain.ToolchainId
            ? StableToolchain : toolchainId == LegacyToolchain.ToolchainId
                ? LegacyToolchain : throw new ArgumentOutOfRangeException(nameof(toolchainId));
        var options = new BuildOptions(BuildConfiguration.Release, Optimize: true, outputKind, AllowUnsafe: false, EmitPortablePdb: true, NullableContextMode.Disable, LanguageVersion: toolchain.CompilerVersion);
        var workspace = new WorkspaceSnapshot(ContractSchemaVersions.WorkspaceSnapshot, 7, 3, GSharpToolchain.LanguageId, files, files[0].Path, sourceOrder, "net10-ref", options);
        return new BuildRequest($"request-{Guid.NewGuid():N}", $"idempotency-{Guid.NewGuid():N}", "pipeline-gsharp-test", toolchainId, workspace.ReferenceSetId, workspace, DateTimeOffset.UtcNow.AddSeconds(30), options, target);
    }

    public static IReadOnlyDictionary<string, string?> WebHostConfiguration(string root) =>
        new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ReleaseId"] = "content",
            ["Worker:WorkerImageId"] = $"sha256:{new string('0', 64)}",
            ["Worker:DotNetHostPath"] = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            [$"Worker:Toolchains:{StableToolchain.ToolchainId}:CompilerVersion"] = StableToolchain.CompilerVersion,
            [$"Worker:Toolchains:{StableToolchain.ToolchainId}:CompilerCommit"] = StableToolchain.CompilerCommit,
            [$"Worker:Toolchains:{StableToolchain.ToolchainId}:CompilerAssemblyPath"] = StableToolchain.CompilerAssemblyPath,
            [$"Worker:Toolchains:{StableToolchain.ToolchainId}:LanguageServerAssemblyPath"] = StableToolchain.LanguageServerAssemblyPath,
            [$"Worker:Toolchains:{LegacyToolchain.ToolchainId}:CompilerVersion"] = LegacyToolchain.CompilerVersion,
            [$"Worker:Toolchains:{LegacyToolchain.ToolchainId}:CompilerCommit"] = LegacyToolchain.CompilerCommit,
            [$"Worker:Toolchains:{LegacyToolchain.ToolchainId}:CompilerAssemblyPath"] = LegacyToolchain.CompilerAssemblyPath,
            [$"Worker:Toolchains:{LegacyToolchain.ToolchainId}:LanguageServerAssemblyPath"] = LegacyToolchain.LanguageServerAssemblyPath,
            ["Worker:WorkRoot"] = Path.Combine(root, "web-work"),
            ["Worker:MaximumProcessOutputBytes"] = (1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["Worker:MaximumProcessWorkingSetBytes"] = (512L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ReferenceSets:net10-ref:Path"] = TestReferenceSets.Net10.Path,
            ["ReferenceSets:net10-ref:TargetFramework"] = "net10.0",
            ["ReferenceSets:net10-ref:FrameworkVersion"] = TestReferenceSets.Net10.Version,
        };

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
            catch (IOException) when (attempt < 9)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException) when (attempt < 9)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static void EnsureToolsExist()
    {
        foreach (var toolchain in new[] { StableToolchain, LegacyToolchain })
        {
            if (!File.Exists(toolchain.CompilerAssemblyPath) || !File.Exists(toolchain.LanguageServerAssemblyPath))
            {
                throw new InvalidOperationException($"The fixed G# v{toolchain.CompilerVersion} compiler and language server must be built under " + $"artifacts/source-cache/gsharp-v{toolchain.CompilerVersion}/out/bin/Release before running G# worker tests.");
            }
        }
    }

    private static GSharpTestToolchain CreateToolchain(string toolchainId)
    {
        var version = PinnedToolchainProperty(toolchainId, "version");
        var sourceRoot = Path.Combine(RepositoryRoot, "artifacts", "source-cache", $"gsharp-v{version}", "out", "bin", "Release");
        return new GSharpTestToolchain(toolchainId, version, PinnedToolchainProperty(toolchainId, "commit"), Path.Combine(sourceRoot, "Compiler", "gsc.dll"), Path.Combine(sourceRoot, "LanguageServer", "GSharp.LanguageServer.dll"));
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

    private static string PinnedToolchainProperty(string toolchainId, string propertyName)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot, "profiles", "versions.json")));
        var toolchain = document.RootElement.GetProperty("toolchains").GetProperty("gsharp").EnumerateArray().Single(item => item.GetProperty("id").GetString() == toolchainId);
        return toolchain.GetProperty(propertyName).GetString() ?? throw new InvalidDataException($"profiles/versions.json toolchains.gsharp {toolchainId}.{propertyName} is missing.");
    }
}

/// <summary>A pinned G# release built under artifacts/source-cache by eng/test.ps1.</summary>
internal sealed record GSharpTestToolchain(string ToolchainId, string CompilerVersion, string CompilerCommit, string CompilerAssemblyPath, string LanguageServerAssemblyPath);
