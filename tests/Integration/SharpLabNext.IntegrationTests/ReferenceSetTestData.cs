using System.Text.Json.Nodes;
using SharpLabNext.Testing;

namespace SharpLabNext.IntegrationTests;

/// <summary>Copies the net10/net11 reference sets, plus SharpLab.Runtime, into a temporary root for worker processes.</summary>
internal sealed class ReferenceSetTestData : IDisposable
{
    private readonly IReadOnlyDictionary<string, TestReferenceSet> sets;

    private ReferenceSetTestData(string root, IReadOnlyDictionary<string, TestReferenceSet> sets)
    {
        Root = root;
        this.sets = sets;
    }

    public string Root { get; }

    public string PathFor(string referenceSetId) => sets[referenceSetId].Path;

    public void AddToEnvironment(IDictionary<string, string?> environment, params string[] referenceSetIds)
    {
        foreach (var referenceSetId in referenceSetIds)
        {
            var set = sets[referenceSetId];
            var prefix = $"ReferenceSets__{referenceSetId}__";
            environment[prefix + "Path"] = set.Path;
            environment[prefix + "TargetFramework"] = set.TargetFramework;
            environment[prefix + "FrameworkVersion"] = set.Version;
        }
    }

    public static Task<ReferenceSetTestData> CreateAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = Path.Combine(Path.GetTempPath(), $"SharpLabNext.ReferenceSets.{Guid.NewGuid():N}");
        try
        {
            var sets = new[] { Copy(root, TestReferenceSets.Net10), Copy(root, TestReferenceSets.Net11) }.ToDictionary(static set => set.Id, StringComparer.Ordinal);
            return Task.FromResult(new ReferenceSetTestData(root, sets));
        }
        catch
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            throw;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }

    private static TestReferenceSet Copy(string root, TestReferenceSet source)
    {
        var destination = Directory.CreateDirectory(Path.Combine(root, source.Id)).FullName;
        foreach (var path in Directory.EnumerateFiles(source.Path, "*.dll", SearchOption.TopDirectoryOnly))
            File.Copy(path, Path.Combine(destination, Path.GetFileName(path)));
        File.Copy(typeof(SharpLab.Runtime.RuntimeServices).Assembly.Location, Path.Combine(destination, "SharpLab.Runtime.dll"), overwrite: true);
        var descriptor = new JsonObject { ["id"] = source.Id, ["targetFramework"] = source.TargetFramework, ["version"] = source.Version };
        File.WriteAllText(Path.Combine(destination, "reference-set.json"), descriptor.ToJsonString());
        return source with { Path = destination };
    }
}
