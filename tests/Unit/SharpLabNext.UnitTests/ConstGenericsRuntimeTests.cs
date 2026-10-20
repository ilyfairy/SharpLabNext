using System.Security.Cryptography;
using System.Text.Json;
using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.Catalog;
using SharpLabNext.Contracts;
using SharpLabNext.RuntimeProfile.Sdk;
using SharpLabNext.RuntimeSupervisor;

namespace SharpLabNext.UnitTests;

public sealed class ConstGenericsRuntimeTests
{
    private const string Commit = "79f7f1408b2c811904c983419b45139e654f1e46";
    private const string RuntimeImageTag = "sharplabnext/runtime-const-generics-linux-x64:content";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task RuntimeProfileDeclaresOnlyTheAtomicFeatureContract()
    {
        var profilePath = Path.Combine(FindRepositoryRoot(), "profiles", "runtimes", "const-generics-linux-x64.json");
        await using var stream = File.OpenRead(profilePath);
        var profile = await JsonSerializer.DeserializeAsync<RuntimeProfileDefinition>(stream, JsonOptions, TestContext.Current.CancellationToken);

        Assert.NotNull(profile);
        Assert.Empty(RuntimeProfileValidation.ValidatePackage(profile, requireDigestPinnedImage: false));
        Assert.Equal("coreclr-const-generics", profile.Family);
        Assert.Equal(Commit, profile.RuntimeCommit);
        Assert.Equal(Commit, profile.JitCommit);
        Assert.Equal(RuntimeImageTag, profile.Image);
        Assert.Equal(RuntimeImageTag, profile.RuntimeImageId);
        Assert.Equal(["runtime.const-generics.v1"], profile.ProvidedRuntimeFeatureTags);
        Assert.Equal(["metadata.const-generics.v1"], profile.ProvidedMetadataFeatureTags);
        Assert.Equal("/usr/share/dotnet/dotnet", profile.Operations?.Run?.Command.Executable);
    }

    [Fact]
    public async Task CatalogDoesNotAdvertiseUnsupportedConstGenericsTransforms()
    {
        var catalog = await CatalogLoader.LoadCatalogAsync(Path.Combine(FindRepositoryRoot(), "profiles", "catalog", "catalog.json"), TestContext.Current.CancellationToken);
        var runtime = Assert.Single(catalog.Runtimes, static item => item.Id == "const-generics-linux-x64");
        var processor = Assert.Single(catalog.ArtifactProcessors, static item => item.Id == "artifacts-const-generics");

        Assert.Contains("inspection", runtime.Capabilities);
        Assert.DoesNotContain("execution-flow", runtime.Capabilities);
        Assert.Equal(["il", "decompiled-csharp", "il-verify"], processor.Capabilities);
        Assert.Empty(processor.Transformations);
    }

    [Fact]
    public void OrdinaryRuntimeRejectsConstGenericsArtifact()
    {
        var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(ConstGenericsManifest(), OrdinaryRuntime()));

        Assert.Equal("incompatible-artifact", exception.Code);
        Assert.Equal(WorkerErrorCategory.IncompatibleArtifact, exception.Category);
    }

    [Fact]
    public void RuntimeWithMatchingFamilyButMissingTagsRejectsConstGenericsArtifact()
    {
        var profile = OrdinaryRuntime();
        profile.Family = "coreclr-const-generics";

        var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(ConstGenericsManifest(), profile));

        Assert.Equal("incompatible-feature-tags", exception.Code);
    }

    [Fact]
    public void ConstGenericsRuntimeRejectsOrdinaryArtifact()
    {
        var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(OrdinaryManifest(), ConstGenericsRuntime()));

        Assert.Equal("incompatible-artifact", exception.Code);
    }

    [Fact]
    public void ConstGenericsRuntimeAcceptsMatchingAtomicArtifact()
    {
        RuntimeJobExecutor.ValidateCompatibility(ConstGenericsManifest(), ConstGenericsRuntime());
    }

    private static RuntimeProfileOptions OrdinaryRuntime() => new()
    {
        Id = "dotnet-10-linux-x64",
        Image = "sharplabnext/runtime-dotnet10:content",
        Family = "coreclr",
        RuntimeVersion = "10.0.9",
        JitVersion = "10.0.9",
        RuntimeImageId = "test-image",
        AcceptedArtifactFormats = ["dotnet-managed-pe-v1"],
        Capabilities = ["run", "jit-asm"],
        AllowedSecurityPolicyIds = ["runtime-job-default"]
    };

    private static RuntimeProfileOptions ConstGenericsRuntime() => new()
    {
        Id = "const-generics-linux-x64",
        Image = "sharplabnext/runtime-const-generics:content",
        Family = "coreclr-const-generics",
        RuntimeVersion = "9.0.0-const-generics.79f7f140",
        RuntimeCommit = Commit,
        JitVersion = "9.0.0-const-generics.79f7f140",
        JitCommit = Commit,
        RuntimeImageId = "test-image",
        AcceptedArtifactFormats = ["dotnet-managed-pe-v1"],
        Capabilities = ["run", "jit-asm"],
        ProvidedRuntimeFeatureTags = ["runtime.const-generics.v1"],
        ProvidedMetadataFeatureTags = ["metadata.const-generics.v1"],
        AllowedSecurityPolicyIds = ["runtime-job-default"]
    };

    private static ArtifactManifest ConstGenericsManifest() => Manifest("coreclr-const-generics", ["runtime.const-generics.v1"], ["metadata.const-generics.v1"]);

    private static ArtifactManifest OrdinaryManifest() => Manifest("coreclr", [], []);

    private static ArtifactManifest Manifest(string family, IReadOnlyList<string> runtimeFeatureTags, IReadOnlyList<string> metadataFeatureTags)
    {
        var artifactRef = new ArtifactRef($"sha256:{new string('a', 64)}");
        return new ArtifactManifest(
            1,
            artifactRef,
            new ArtifactProducer("content", "csharp", family == "coreclr-const-generics" ? "roslyn-const-generics" : "roslyn-stable", "test", null, "test-image"),
            family == "coreclr-const-generics" ? "const-generics-ref" : "net10-ref",
            family == "coreclr-const-generics" ? "net9.0-const-generics" : "net10.0",
            "dotnet-managed-pe-v1",
            new ArtifactRuntimeRequirement(family, [], "anycpu", runtimeFeatureTags),
            metadataFeatureTags,
            BuildOutputKind.Console,
            "app.dll",
            "Program.Main",
            [],
            null,
            null);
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

        throw new InvalidOperationException("Repository root was not found.");
    }
}
