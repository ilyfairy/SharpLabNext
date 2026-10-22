using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Conformance;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.CppCli.Tests;

public sealed class CppCliWorkerEndpointTests
{
    private static readonly JsonSerializerOptions JsonOptions = ContractJson.CreateSerializerOptions();

    [Fact]
    public async Task EndpointExposesBuildOnlyWorkerAndMixedModeArtifact()
    {
        var root = CppCliTestSettings.CreateRoot();
        try
        {
            await using var factory = new CppCliWebApplicationFactory(root);
            using var client = factory.CreateClient();
            var manifest = CppCliTestSettings.LoadManifest();
            var scenario = new LanguageWorkerConformanceScenario(
                new ServiceIdentity(CppCliTestSettings.ToolchainId, ServiceKind.ToolchainWorker, "content", ProtocolVersion.WorkerV1, manifest.Capabilities, "ready"),
                $"sha256:{new string('0', 64)}",
                manifest,
                CppCliTestSettings.CreateRequest(BuildTarget.CompileCheck),
                CppCliTestSettings.CreateRequest(BuildTarget.Artifact),
                Lsp: null);

            var report = await new LanguageWorkerConformanceRunner(client).VerifyAsync(scenario, TestContext.Current.CancellationToken);

            Assert.True(report.Succeeded);
            Assert.Contains("lsp-not-offered", report.PassedChecks);
            var descriptor = await client.GetFromJsonAsync<WorkerDescriptor>("/api/v1/worker/describe", JsonOptions, TestContext.Current.CancellationToken);
            var referenceSet = Assert.Single(descriptor!.ReferenceSets!);
            Assert.Equal(CppCliToolchain.ReferenceSetId, referenceSet.Id);
            Assert.Equal(CppCliToolchain.TargetFramework, referenceSet.TargetFramework);
            Assert.Equal(CppCliToolchain.FrameworkVersion, referenceSet.Version);
            using var response = await client.PostAsJsonAsync("/api/v1/build", CppCliTestSettings.CreateRequest(BuildTarget.Artifact), JsonOptions, TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(response.IsSuccessStatusCode, body);
            var build = JsonSerializer.Deserialize<LanguageWorkerBuildHttpResponse>(body, JsonOptions);
            Assert.NotNull(build);
            Assert.Equal(BuildOutcome.Succeeded, Assert.IsType<BuildResult>(build.Result).Outcome);
            Assert.Equal(CppCliToolchain.ArtifactFormat, build.DevelopmentArtifact!.ArtifactFormat);
            Assert.Equal("netfx-clr-wine", build.DevelopmentArtifact.Manifest.RuntimeRequirement.Family);
        }
        finally
        {
            CppCliTestSettings.DeleteRoot(root);
        }
    }
}

internal sealed class CppCliWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly IReadOnlyDictionary<string, string?> _previousEnvironment;

    private readonly string _root;

    public CppCliWebApplicationFactory(string root)
    {
        _root = root;
        var configuration = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ReleaseId"] = "content",
            ["Worker:CompilerVersion"] = CppCliTestSettings.CompilerVersion,
            ["Worker:WorkerImageId"] = $"sha256:{new string('0', 64)}",
            ["Worker:CompilerPath"] = Path.Combine(root, "cl"),
            ["Worker:WorkRoot"] = Path.Combine(root, "web-work")
        };
        var previous = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in configuration)
        {
            var environmentKey = key.Replace(":", "__", StringComparison.Ordinal);
            previous[environmentKey] = Environment.GetEnvironmentVariable(environmentKey);
            Environment.SetEnvironmentVariable(environmentKey, value);
        }
        _previousEnvironment = previous;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<ICompilerProcessRunner>();
            services.AddSingleton(CppCliTestSettings.CreateSandbox(_root, new FakeExternalCompiler(FakeExternalCompiler.Succeeded(CppCliTestSettings.CreateMixedModePe()))));
        });
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            foreach (var (key, value) in _previousEnvironment)
                Environment.SetEnvironmentVariable(key, value);
        }
    }
}
