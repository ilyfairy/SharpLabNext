using SharpLabNext.Contracts;

namespace SharpLabNext.ArtifactWorker.Tests;

public sealed class ArtifactWorkerHealthServiceTests
{
    [Fact]
    public void WorkerWithoutReferenceSetsIsUnhealthy()
    {
        var root = CreateRoot();
        try
        {
            var health = new ArtifactWorkerHealthService(CreateSettings(root, new Dictionary<string, ArtifactReferenceSet>())).Check();

            Assert.Equal(HealthStatus.Unhealthy, health.Status);
            Assert.Contains(health.Checks, static item => item is { Name: "reference-sets", Status: HealthStatus.Unhealthy });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WorkerWithReferenceSetsIsHealthy()
    {
        var root = CreateRoot();
        try
        {
            var referenceSets = new Dictionary<string, ArtifactReferenceSet> { ["net10-ref"] = new("net10-ref", [root], "System.Runtime") };

            var health = new ArtifactWorkerHealthService(CreateSettings(root, referenceSets)).Check();

            Assert.Equal(HealthStatus.Healthy, health.Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ArtifactWorkerSettings CreateSettings(string root, IReadOnlyDictionary<string, ArtifactReferenceSet> referenceSets)
    {
        var processorPath = Path.Combine(root, "processor.dll");
        File.WriteAllBytes(processorPath, []);
        return new ArtifactWorkerSettings(
            new ArtifactWorkerIdentity("release", $"sha256:{new string('1', 64)}", "artifacts-default", "10.1.0.8386", "10.0.9"),
            ArtifactProcessorLimits.Default,
            "http://artifact-store:8080",
            processorPath,
            "dotnet",
            Path.Combine(root, "work"),
            referenceSets,
            new HashSet<string>(["default"], StringComparer.Ordinal));
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"sharplabnext-artifact-health-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }
}
