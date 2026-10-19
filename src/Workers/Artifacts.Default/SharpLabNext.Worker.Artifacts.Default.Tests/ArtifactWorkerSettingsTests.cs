using Microsoft.Extensions.Configuration;

namespace SharpLabNext.ArtifactWorker.Tests;

public sealed class ArtifactWorkerSettingsTests
{
    [Fact]
    public void DiscoveredReferenceSetsUseTheirCoreLibraryAsSystemModule()
    {
        var root = Path.Combine(Path.GetTempPath(), $"sharplabnext-artifact-sets-{Guid.NewGuid():N}");
        try
        {
            WriteReferenceSet(root, "netfx48-managed-ref", "net48", "mscorlib.dll");
            WriteReferenceSet(root, "net10-ref", "net10.0", "System.Runtime.dll");
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ReferenceSets:Root"] = root }).Build();

            var settings = ArtifactWorkerSettings.FromConfiguration(configuration, root);

            Assert.Equal("mscorlib", settings.ReferenceSets["netfx48-managed-ref"].SystemModuleName);
            Assert.Equal("System.Runtime", settings.ReferenceSets["net10-ref"].SystemModuleName);
            Assert.Equal([Path.Combine(root, "net10-ref")], settings.ReferenceSets["net10-ref"].Paths);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void WriteReferenceSet(string root, string id, string targetFramework, string coreLibrary)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
        File.WriteAllBytes(Path.Combine(directory, coreLibrary), []);
        File.WriteAllText(Path.Combine(directory, "reference-set.json"), $$"""{ "id": "{{id}}", "targetFramework": "{{targetFramework}}", "version": "1.0.0" }""");
    }
}
