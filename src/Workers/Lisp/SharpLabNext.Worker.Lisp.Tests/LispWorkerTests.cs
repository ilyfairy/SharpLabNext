using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Testing;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.Lisp.Tests;

public sealed class LispWorkerTests
{
    [Fact]
    public async Task BuildUsesSandboxResponseAndPublishesDotClContract()
    {
        var root = CreateRoot();
        try
        {
            var settings = CreateSettings(root);
            WriteRuntimeAssets(settings.DotclDirectory);
            var runner = new RecordingCompilerSandboxRunner(new LispCompilerResponse(123, CompilationSucceeded: true, EmitSucceeded: true, [0x4d, 0x5a, 1, 2, 3], []));
            var manifest = LoadManifest();
            var service = new LispBuildService(new LispReferenceSetProvider(settings.ReferenceSets), runner, settings, manifest);

            var execution = await service.BuildAsync(CreateRequest(BuildTarget.Artifact, "(format t \"hello~%\")"), TestContext.Current.CancellationToken);

            var result = Assert.IsType<BuildResult>(execution.Result);
            Assert.Equal(BuildOutcome.Succeeded, result.Outcome);
            var artifact = Assert.IsType<LanguageWorkerArtifactEnvelope>(execution.Artifact);
            Assert.Equal(LispToolchain.EntryAssembly, artifact.Manifest.EntryAssembly);
            Assert.Equal([LispToolchain.MetadataFeatureTag], artifact.Manifest.MetadataFeatureTags);
            Assert.Equal(ArtifactRuntimeLaunchers.DotCl, artifact.Manifest.Metadata!["runtimeLauncher"]);
            Assert.True(ArtifactRuntimeLaunchers.IsTrustedDotClManifest(artifact.Manifest));
            Assert.Single(artifact.Manifest.Files, static file => file.Role == ArtifactFileRoles.ProcessorAssembly && file.Path == LispToolchain.UserFaslName);
            Assert.Single(artifact.Manifest.Files, static file => file.Role == ArtifactFileRoles.License && file.Path == LispToolchain.LicenseName);
            Assert.Single(artifact.Manifest.Files, static file => file.Role == ArtifactFileRoles.RuntimeAsset && file.Path == ArtifactRuntimeLaunchers.DotClWindowsEntryAssembly);
            Assert.Single(artifact.Manifest.Files, static file => file.Role == ArtifactFileRoles.RuntimeAsset && file.Path == ArtifactRuntimeLaunchers.DotClWindowsCore);
            Assert.Equal(LispCompilerChild.ChildArgument, runner.ChildArgument);
            Assert.InRange(runner.Timeout, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WorkspacePolicyRejectsPackageLoadingButIgnoresCommentsStringsAndCharacterLiterals()
    {
        var manifest = LoadManifest();
        var accepted = CreateRequest(BuildTarget.CompileCheck, "; ql:quickload\n(format t \"nuget:require\")\n#\\;");

        var workspace = LispWorkspaceValidator.Validate(accepted, manifest);

        Assert.Single(workspace.OrderedFiles);
        Assert.Throws<LispBuildRequestValidationException>(() => LispWorkspaceValidator.Validate(CreateRequest(BuildTarget.CompileCheck, "(ql:quickload :alexandria)"), manifest));
        Assert.Throws<LispBuildRequestValidationException>(() => LispWorkspaceValidator.Validate(CreateRequest(BuildTarget.CompileCheck, "(format t \"x\")", "bad\nname.lisp"), manifest));
    }

    [Fact]
    public void CompilerChildLoadsPinnedSettingsFromThePublishedApplicationDirectory()
    {
        var builder = LispCompilerChild.CreateBuilder();
        // Production images mount /reference-sets; the host test points discovery at the materialized sets.
        builder.Configuration["ReferenceSets:Root"] = TestReferenceSets.Root;

        var settings = LispWorkerSettings.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);

        Assert.Equal(AppContext.BaseDirectory, builder.Environment.ContentRootPath);
        Assert.Equal(LispToolchain.ToolchainId, settings.CompilerSandbox.Id);
        Assert.Equal(new Uri("http://runtime-supervisor:8080"), settings.CompilerSandbox.BaseAddress);
    }

    private static LispWorkerSettings CreateSettings(string root) => new(
        new LispWorkerIdentity("test-release", LispToolchain.CompilerVersion, LispToolchain.CompilerCommit, $"sha256:{new string('a', 64)}"),
        CompilerProcessIsolationOptions.Default with { Enabled = true, MaximumConcurrentProcesses = 2 },
        new LispCompilerSandboxSettings(LispToolchain.ToolchainId, new Uri("http://runtime-supervisor:8080")),
        Path.Combine(root, "work"),
        Path.Combine(root, "dotcl"),
        Path.Combine(root, "dotcl", "runtime"),
        Path.Combine(root, "dotcl", LispToolchain.CoreName),
        [new LispReferenceSetDefinition("net10-ref", TestReferenceSets.Net10.Path, "net10.0", TestReferenceSets.Net10.Version)]);

    private static BuildRequest CreateRequest(BuildTarget target, string source, string path = "Program.lisp")
    {
        var options = new BuildOptions(BuildConfiguration.Release, Optimize: true, BuildOutputKind.Console, AllowUnsafe: false, EmitPortablePdb: false, NullableContextMode.Disable, LanguageVersion: "latest");
        var workspace = new WorkspaceSnapshot(ContractSchemaVersions.WorkspaceSnapshot, 7, 3, LispToolchain.LanguageId, [new WorkspaceFile(path, 1, source)], path, [path], "net10-ref", options);
        return new BuildRequest($"request-{Guid.NewGuid():N}", $"idempotency-{Guid.NewGuid():N}", "pipeline-lisp-test", LispToolchain.ToolchainId, workspace.ReferenceSetId, workspace, DateTimeOffset.UtcNow.AddSeconds(60), options, target);
    }

    private static LanguageWorkerCapabilityManifest LoadManifest()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var path = Path.Combine(directory.FullName, "src", "Workers", "Lisp", "SharpLabNext.Worker.Lisp", "language-worker.json");
            if (File.Exists(path))
                return LanguageWorkerCapabilityManifestSerializer.Load(path);
            directory = directory.Parent;
        }
        throw new InvalidOperationException("The repository root could not be located.");
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "SharpLabNext-LispTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void WriteRuntimeAssets(string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var name in new[] { LispToolchain.EntryAssembly, LispToolchain.RuntimeSupportAssemblyName, LispToolchain.RuntimeDependenciesName, LispToolchain.RuntimeConfigName, LispToolchain.CoreName, LispToolchain.LicenseName, "runtime" })
            File.WriteAllBytes(Path.Combine(directory, name), [1, 2, 3]);
        var windowsDirectory = Path.Combine(directory, LispToolchain.WindowsRuntimeDirectory);
        Directory.CreateDirectory(windowsDirectory);
        foreach (var name in new[] { LispToolchain.EntryAssembly, LispToolchain.RuntimeSupportAssemblyName, LispToolchain.RuntimeDependenciesName, LispToolchain.RuntimeConfigName, LispToolchain.CoreName })
            File.WriteAllBytes(Path.Combine(windowsDirectory, name), [4, 5, 6]);
    }

    private sealed class RecordingCompilerSandboxRunner(LispCompilerResponse response) : ICompilerProcessRunner
    {
        public string? ChildArgument { get; private set; }

        public TimeSpan Timeout { get; private set; }

        public Task<TResponse> RunAsync<TRequest, TResponse>(string childArgument, TRequest request, TimeSpan timeout, CancellationToken cancellationToken) where TRequest : class where TResponse : class
        {
            ChildArgument = childArgument;
            Timeout = timeout;
            return Task.FromResult((TResponse)(object)response);
        }
    }
}
