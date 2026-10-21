using Microsoft.Extensions.Configuration;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.CppCli.Tests;

public sealed class CppCliWorkerConfigurationTests
{
    [Fact]
    public void ConfigurationAllowsCompilerIdentityWithoutCommit()
    {
        var root = CppCliTestSettings.CreateRoot();
        try
        {
            var configuration = Configuration(root);
            var settings = CppCliSettings.FromConfiguration(configuration);
            var identity = CompilerWorkerIdentity.FromConfiguration(configuration);

            Assert.Equal(CppCliTestSettings.CompilerVersion, identity.CompilerVersion);
            Assert.Null(identity.CompilerCommit);
            Assert.Equal(Path.Combine(root, "cl"), settings.CompilerPath);
            Assert.Equal(100, CompilerProcessLimits.FromConfiguration(configuration, CppCliToolchain.DefaultLimits).MaximumDiagnostics);
        }
        finally
        {
            CppCliTestSettings.DeleteRoot(root);
        }
    }

    [Fact]
    public void RelativeCompilerPathIsRejected()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Worker:CompilerVersion"] = CppCliTestSettings.CompilerVersion,
                ["Worker:CompilerPath"] = "cl"
            }).Build();

        var exception = Assert.Throws<InvalidOperationException>(() => CppCliSettings.FromConfiguration(configuration));

        Assert.Contains("absolute host path", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ManifestAdvertisesOnlyRealInitialCapabilities()
    {
        var manifest = CppCliTestSettings.LoadManifest();

        Assert.Equal(CppCliTestSettings.ToolchainId, manifest.WorkerId);
        Assert.Equal(CppCliTestSettings.LanguageId, manifest.LanguageId);
        Assert.Equal(["artifact", "compile-check"], manifest.Capabilities);
        Assert.Equal([CppCliToolchain.ArtifactFormat], manifest.ProducedArtifactFormats);
        Assert.Equal([CppCliToolchain.ReferenceSetId], manifest.SupportedReferenceSetIds);
        Assert.Equal(1, manifest.Limits.MaximumConcurrentBuilds);
    }

    private static IConfiguration Configuration(string root) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ReleaseId"] = "test-release",
                ["Worker:CompilerVersion"] = CppCliTestSettings.CompilerVersion,
                ["Worker:WorkerImageId"] = $"sha256:{new string('a', 64)}",
                ["Worker:CompilerPath"] = Path.Combine(root, "cl"),
                ["Worker:WorkRoot"] = Path.Combine(root, "work")
            }).Build();
}
