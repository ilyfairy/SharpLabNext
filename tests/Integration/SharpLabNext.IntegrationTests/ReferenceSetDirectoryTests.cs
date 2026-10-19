using Microsoft.Extensions.Configuration;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.IntegrationTests;

public sealed class ReferenceSetDirectoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sharplabnext-reference-sets-").FullName;

    [Fact]
    public void DiscoversOnlyDirectoriesWithADescriptor()
    {
        Write("net10-ref", """{ "id": "net10-ref", "targetFramework": "net10.0", "version": "10.0.10" }""");
        Directory.CreateDirectory(Path.Combine(_root, "not-a-reference-set"));

        var set = Assert.Single(ReferenceSetDirectory.Discover(_root));

        Assert.Equal(new SharpLabNext.Contracts.ReferenceSetInfo("net10-ref", "net10.0", "10.0.10"), set.Info);
        Assert.Equal(Path.Combine(_root, "net10-ref"), set.Path);
    }

    [Fact]
    public void ExplicitConfigurationOverridesADiscoveredSet()
    {
        Write("net10-ref", """{ "id": "net10-ref", "targetFramework": "net10.0", "version": "10.0.10" }""");
        var explicitPath = Directory.CreateDirectory(Path.Combine(_root, "elsewhere")).FullName;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ReferenceSets:Root"] = _root,
            ["ReferenceSets:net10-ref:Path"] = explicitPath,
            ["ReferenceSets:net10-ref:TargetFramework"] = "net10.0",
            ["ReferenceSets:net10-ref:FrameworkVersion"] = "10.0.99"
        }).Build();

        var set = Assert.Single(ReferenceSetDirectory.Load(configuration, _root));

        Assert.Equal("10.0.99", set.Version);
        Assert.Equal(explicitPath, set.Path);
    }

    [Fact]
    public void DescriptorWithoutVersionIsRejected()
    {
        Write("net10-ref", """{ "id": "net10-ref", "targetFramework": "net10.0" }""");

        Assert.Throws<InvalidDataException>(() => ReferenceSetDirectory.Discover(_root));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string id, string descriptor)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_root, id)).FullName;
        File.WriteAllText(Path.Combine(directory, ReferenceSetDirectory.DescriptorFileName), descriptor);
    }
}
