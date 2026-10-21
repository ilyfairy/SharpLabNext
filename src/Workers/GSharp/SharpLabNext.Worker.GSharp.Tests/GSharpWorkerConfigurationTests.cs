using Microsoft.Extensions.Configuration;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.GSharp.Tests;

public sealed class GSharpWorkerConfigurationTests
{
    [Fact]
    public void ConfigurationLoadsIndependentToolchainProfiles()
    {
        var values = new Dictionary<string, string?>
        {
            [$"Worker:Toolchains:{GSharpToolchain.ToolchainId}:CompilerVersion"] = "0.3.33",
            [$"Worker:Toolchains:{GSharpToolchain.ToolchainId}:CompilerCommit"] = new('a', 40),
            [$"Worker:Toolchains:{GSharpToolchain.ToolchainId}:CompilerAssemblyPath"] = "stable/gsc.dll",
            [$"Worker:Toolchains:{GSharpToolchain.ToolchainId}:LanguageServerAssemblyPath"] = "stable/GSharp.LanguageServer.dll",
            [$"Worker:Toolchains:{GSharpToolchain.LegacyToolchainId}:CompilerVersion"] = "0.3.8",
            [$"Worker:Toolchains:{GSharpToolchain.LegacyToolchainId}:CompilerCommit"] = new('b', 40),
            [$"Worker:Toolchains:{GSharpToolchain.LegacyToolchainId}:CompilerAssemblyPath"] = "legacy/gsc.dll",
            [$"Worker:Toolchains:{GSharpToolchain.LegacyToolchainId}:LanguageServerAssemblyPath"] = "legacy/GSharp.LanguageServer.dll",
            ["ReferenceSets:net10-ref:Path"] = ".",
            ["ReferenceSets:net10-ref:TargetFramework"] = "net10.0",
            ["ReferenceSets:net10-ref:FrameworkVersion"] = "10.0.9"
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var settings = GSharpSettings.FromConfiguration(configuration);
        var identity = CompilerWorkerIdentity.FromConfiguration(configuration);

        Assert.Equal(2, settings.Toolchains.Count);
        Assert.Equal("0.3.33", identity.CompilerFor(GSharpToolchain.ToolchainId).Version);
        Assert.Equal("0.3.8", identity.CompilerFor(GSharpToolchain.LegacyToolchainId).Version);
        Assert.NotEqual(settings.Paths(GSharpToolchain.ToolchainId).CompilerAssemblyPath, settings.Paths(GSharpToolchain.LegacyToolchainId).CompilerAssemblyPath);
    }

    [Theory]
    [InlineData("0.3.8", "0.3")]
    [InlineData("0.4.0-preview.1", "0.4")]
    public void FeatureVersionUsesSemanticVersionMajorAndMinor(string compilerVersion, string expected)
    {
        Assert.Equal(expected, GSharpToolchain.FeatureVersion(compilerVersion));
    }

    [Theory]
    [InlineData("0.3")]
    [InlineData("v0.3.8")]
    [InlineData("0.03.8")]
    public void InvalidCompilerVersionFailsDuringConfiguration(string compilerVersion)
    {
        var configuration = CreateConfiguration(compilerVersion, GSharpTestSettings.CompilerCommit);

        var exception = Assert.Throws<InvalidOperationException>(() => ValidatePins(configuration));

        Assert.Contains($"Worker:Toolchains:{GSharpToolchain.ToolchainId}:CompilerVersion", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("723cbdae")]
    [InlineData("723cbdaeb3374ce9c7b36a6bf2c4e97ba25edf0z")]
    public void InvalidCompilerCommitFailsDuringConfiguration(string compilerCommit)
    {
        var configuration = CreateConfiguration(GSharpTestSettings.CompilerVersion, compilerCommit);

        var exception = Assert.Throws<InvalidOperationException>(() => ValidatePins(configuration));

        Assert.Contains($"Worker:Toolchains:{GSharpToolchain.ToolchainId}:CompilerCommit", exception.Message, StringComparison.Ordinal);
    }

    private static void ValidatePins(IConfiguration configuration) => GSharpToolchain.ValidatePins(CompilerWorkerIdentity.FromConfiguration(configuration), [GSharpToolchain.ToolchainId]);

    private static IConfiguration CreateConfiguration(string compilerVersion, string compilerCommit) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"Worker:Toolchains:{GSharpToolchain.ToolchainId}:CompilerVersion"] = compilerVersion,
                [$"Worker:Toolchains:{GSharpToolchain.ToolchainId}:CompilerCommit"] = compilerCommit,
                [$"Worker:Toolchains:{GSharpToolchain.ToolchainId}:CompilerAssemblyPath"] = "gsc.dll",
                [$"Worker:Toolchains:{GSharpToolchain.ToolchainId}:LanguageServerAssemblyPath"] = "GSharp.LanguageServer.dll",
                ["ReferenceSets:net10-ref:Path"] = ".",
                ["ReferenceSets:net10-ref:TargetFramework"] = "net10.0",
                ["ReferenceSets:net10-ref:FrameworkVersion"] = "10.0.9"
            })
.Build();
}
