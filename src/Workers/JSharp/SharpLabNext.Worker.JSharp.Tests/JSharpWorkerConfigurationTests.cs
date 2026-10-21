using Microsoft.Extensions.Configuration;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.JSharp.Tests;

public sealed class JSharpWorkerConfigurationTests
{
    [Fact]
    public void ProductionSettingsMatchOperatorImageExportPaths()
    {
        var settingsPath = Path.Combine(JSharpTestSettings.RepositoryRoot, "src", "Workers", "JSharp", "SharpLabNext.Worker.JSharp", "appsettings.json");
        using var stream = File.OpenRead(settingsPath);
        var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();

        Assert.Equal("/usr/lib/wine/wine64", configuration["Worker:CompilerHostPath"]);
        Assert.Equal("/opt/sharplabnext/jsharp20/vjc.exe", configuration["Worker:CompilerPath"]);
    }

    [Fact]
    public void ConfigurationRequiresOperatorIdentitiesAndAbsoluteCompilerPaths()
    {
        var root = JSharpTestSettings.CreateRoot();
        try
        {
            var configuration = Configuration(root);
            var settings = JSharpSettings.FromConfiguration(configuration);
            var identity = CompilerWorkerIdentity.FromConfiguration(configuration);
            var limits = CompilerProcessLimits.FromConfiguration(configuration);

            Assert.Equal(JSharpTestSettings.CompilerVersion, identity.CompilerVersion);
            Assert.Null(identity.CompilerCommit);
            Assert.Equal(JSharpTestSettings.CreateSettings().CompilerHostPath, settings.CompilerHostPath);
            Assert.Equal(JSharpTestSettings.CreateSettings().CompilerPath, settings.CompilerPath);
            Assert.Equal(100, limits.MaximumDiagnostics);
            Assert.Equal(25, limits.MemoryPollIntervalMilliseconds);
        }
        finally
        {
            JSharpTestSettings.DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData("Worker:CompilerHostPath")]
    [InlineData("Worker:CompilerPath")]
    public void RelativeCompilerPathsAreRejected(string key)
    {
        var root = JSharpTestSettings.CreateRoot();
        try
        {
            var values = Values(root);
            values[key] = "relative/path";
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

            var exception = Assert.Throws<InvalidOperationException>(() => JSharpSettings.FromConfiguration(configuration));

            Assert.Contains("absolute host path", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            JSharpTestSettings.DeleteRoot(root);
        }
    }

    [Theory]
    [InlineData("Worker:MaximumProcessOutputBytes", "16777217")]
    [InlineData("Worker:MaximumProcessWorkingSetBytes", "8589934593")]
    [InlineData("Worker:MaximumDiagnostics", "1001")]
    [InlineData("Worker:MemoryPollIntervalMilliseconds", "9")]
    public void ProcessLimitsRejectUnboundedValues(string key, string value)
    {
        var root = JSharpTestSettings.CreateRoot();
        try
        {
            var values = Values(root);
            values[key] = value;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

            Assert.Throws<InvalidOperationException>(() => CompilerProcessLimits.FromConfiguration(configuration));
        }
        finally
        {
            JSharpTestSettings.DeleteRoot(root);
        }
    }

    [Fact]
    public void ManifestAdvertisesOnlyUnregisteredBuildCapabilities()
    {
        var manifest = JSharpTestSettings.LoadManifest();

        Assert.Equal(JSharpTestSettings.ToolchainId, manifest.WorkerId);
        Assert.Equal(JSharpTestSettings.LanguageId, manifest.LanguageId);
        Assert.Equal(["artifact", "compile-check"], manifest.Capabilities);
        Assert.Equal([JSharpToolchain.ArtifactFormat], manifest.ProducedArtifactFormats);
        Assert.Equal([JSharpToolchain.ReferenceSetId], manifest.SupportedReferenceSetIds);
        Assert.Equal(1, manifest.Limits.MaximumConcurrentBuilds);
    }

    private static IConfiguration Configuration(string root) => new ConfigurationBuilder().AddInMemoryCollection(Values(root)).Build();

    private static Dictionary<string, string?> Values(string root)
    {
        var settings = JSharpTestSettings.CreateSettings();
        return new Dictionary<string, string?>
        {
            ["ReleaseId"] = "test-release",
            ["Worker:CompilerVersion"] = JSharpTestSettings.CompilerVersion,
            ["Worker:WorkerImageId"] = $"sha256:{new string('a', 64)}",
            ["Worker:CompilerHostPath"] = settings.CompilerHostPath,
            ["Worker:CompilerPath"] = settings.CompilerPath,
            ["Worker:WorkRoot"] = Path.Combine(root, "configured-work")
        };
    }
}
