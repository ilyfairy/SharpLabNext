using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Conformance;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.JSharp.Tests;

public sealed class JSharpWorkerEndpointTests
{
    private static readonly JsonSerializerOptions JsonOptions = ContractJson.CreateSerializerOptions();

    [Fact]
    public async Task EndpointExposesBuildOnlyWorkerAndX64Clr2Artifact()
    {
        var root = JSharpTestSettings.CreateRoot();
        try
        {
            await using var factory = new JSharpWebApplicationFactory(root);
            using var client = factory.CreateClient();
            var manifest = JSharpTestSettings.LoadManifest();
            var scenario = new LanguageWorkerConformanceScenario(
                new ServiceIdentity(JSharpTestSettings.ToolchainId, ServiceKind.ToolchainWorker, "content", ProtocolVersion.WorkerV1, manifest.Capabilities, "ready"),
                $"sha256:{new string('0', 64)}",
                manifest,
                JSharpTestSettings.CreateRequest(BuildTarget.CompileCheck),
                JSharpTestSettings.CreateRequest(BuildTarget.Artifact),
                Lsp: null);

            var report = await new LanguageWorkerConformanceRunner(client).VerifyAsync(scenario, TestContext.Current.CancellationToken);

            Assert.True(report.Succeeded);
            Assert.Contains("lsp-not-offered", report.PassedChecks);
            var descriptor = await client.GetFromJsonAsync<WorkerDescriptor>("/api/v1/worker/describe", JsonOptions, TestContext.Current.CancellationToken);
            var referenceSet = Assert.Single(descriptor!.ReferenceSets!);
            Assert.Equal(JSharpToolchain.ReferenceSetId, referenceSet.Id);
            Assert.Equal(JSharpToolchain.TargetFramework, referenceSet.TargetFramework);
            Assert.Equal(JSharpToolchain.FrameworkVersion, referenceSet.Version);

            using var response = await client.PostAsJsonAsync("/api/v1/build", JSharpTestSettings.CreateRequest(BuildTarget.Artifact), JsonOptions, TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(response.IsSuccessStatusCode, body);
            var build = JsonSerializer.Deserialize<LanguageWorkerBuildHttpResponse>(body, JsonOptions);
            Assert.NotNull(build);
            var artifact = build.DevelopmentArtifact!;
            Assert.Equal(JSharpToolchain.ArtifactFormat, artifact.ArtifactFormat);
            Assert.Equal("x64", artifact.Manifest.RuntimeRequirement.Architecture);
            Assert.Equal([JSharpToolchain.RuntimeFeatureTag], artifact.Manifest.RuntimeRequirement.RequiredRuntimeFeatureTags);
        }
        finally
        {
            JSharpTestSettings.DeleteRoot(root);
        }
    }
}

internal sealed class JSharpWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly IReadOnlyDictionary<string, string?> _previousEnvironment;

    public JSharpWebApplicationFactory(string root)
    {
        var settings = JSharpTestSettings.CreateSettings();
        var configuration = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ReleaseId"] = "content",
            ["Worker:CompilerVersion"] = JSharpTestSettings.CompilerVersion,
            ["Worker:WorkerImageId"] = $"sha256:{new string('0', 64)}",
            ["Worker:CompilerHostPath"] = settings.CompilerHostPath,
            ["Worker:CompilerPath"] = settings.CompilerPath,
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
            services.RemoveAll<IExternalCompiler>();
            services.AddSingleton<IExternalCompiler>(new FakeExternalCompiler(FakeExternalCompiler.Succeeded(JSharpTestSettings.CreateClr2ManagedPe())));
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
