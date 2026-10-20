using Microsoft.Extensions.Configuration;
using SharpLabNext.ArtifactWorker.Sdk;

namespace SharpLabNext.Worker.Artifacts.JSIL.Tests;

public sealed class JsilWorkerContractTests
{
    [Fact]
    public void CapabilityManifestExposesOnlyOrdinaryManagedPeToJavaScript()
    {
        var manifest = ArtifactWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "artifact-worker.json"));

        Assert.Equal("artifacts-jsil", manifest.WorkerId);
        Assert.Equal(["javascript"], manifest.Capabilities);
        Assert.Equal(["dotnet-managed-pe-v1"], manifest.AcceptedArtifactFormats);
        Assert.Equal(["javascript-v1"], manifest.ProducedArtifactFormats);
        Assert.Equal(["javascript"], manifest.RenderOutputIds);
        Assert.Empty(manifest.TransformIds);
        Assert.Equal(2, manifest.Limits.MaximumConcurrentOperations);
    }

    [Fact]
    public void ReferenceSetSelectionRequiresTheExactTargetFramework()
    {
        var manifest = ArtifactWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "artifact-worker.json"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ReleaseId"] = "test",
                ["Worker:WorkerImageId"] = "test-image",
                ["Worker:Version"] = "0.8.2",
                ["Worker:Commit"] = "1d57d5427c87ab92ffa3ca4b82429cd7509796ba",
                ["Worker:WorkRoot"] = Path.GetTempPath(),
                ["Worker:MonoPath"] = Path.Combine(Path.GetTempPath(), "mono"),
                ["Worker:CompilerPath"] = Path.Combine(Path.GetTempPath(), "JSILc.AnyCPU.exe"),
                ["ArtifactStore:BaseUrl"] = "http://artifact-store/",
                ["ReferenceSets:net10-ref:TargetFramework"] = "net10.0",
                ["ReferenceSets:net10-ref:FrameworkVersion"] = "10.0.0",
                ["ReferenceSets:net10-ref:Path"] = Path.GetTempPath()
            })
.Build();
        var settings = JsilWorkerSettings.FromConfiguration(configuration, manifest, AppContext.BaseDirectory);

        Assert.Equal("net10-ref", settings.GetReferenceSet("net10-ref", "net10.0").Id);
        Assert.Throws<ArtifactWorkerIncompatibleArtifactException>(() => settings.GetReferenceSet("net10-ref", "net11.0"));
        Assert.Throws<ArtifactWorkerIncompatibleArtifactException>(() => settings.GetReferenceSet("const-generics-ref", "net10.0"));
    }

    [Fact]
    public void TemporaryArtifactPathsCannotEscapeTheWorkRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"jsil-path-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            Assert.StartsWith(Path.GetFullPath(root), JsilTemporaryDirectory.ResolvePath(root, "bin/app.dll"), StringComparison.Ordinal);
            Assert.ThrowsAny<ArgumentException>(() => JsilTemporaryDirectory.ResolvePath(root, "../outside.dll"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
