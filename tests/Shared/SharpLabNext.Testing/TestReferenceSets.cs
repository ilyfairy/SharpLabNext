using System.Text.Json;

namespace SharpLabNext.Testing;

public sealed record TestReferenceSet(string Id, string TargetFramework, string Path, string Version);

/// <summary>
/// Locates reference sets for tests: first artifacts/reference-sets (written by eng/tools/reference-sets.cs,
/// which eng/test.ps1 runs), then the reference packs of the installed .NET SDK.
/// </summary>
public static class TestReferenceSets
{
    private static readonly Lazy<TestReferenceSet> Net10Value = new(() => Resolve("net10-ref", "net10.0"));
    private static readonly Lazy<TestReferenceSet> Net11Value = new(() => Resolve("net11-preview-ref", "net11.0"));

    public static TestReferenceSet Net10 => Net10Value.Value;

    public static TestReferenceSet Net11 => Net11Value.Value;

    /// <summary>The materialized reference-set root, suitable for the workers' ReferenceSets:Root setting.</summary>
    public static string Root => Path.Combine(FindRepositoryRoot(), "artifacts", "reference-sets");

    public static TestReferenceSet Resolve(string id, string targetFramework)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFramework);

        var materialized = Path.Combine(Root, id);
        var descriptorPath = Path.Combine(materialized, "reference-set.json");
        if (File.Exists(descriptorPath))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(descriptorPath));
            return new TestReferenceSet(id, targetFramework, materialized, document.RootElement.GetProperty("version").GetString()!);
        }

        foreach (var root in DotNetRoots())
        {
            var packRoot = Path.Combine(root, "packs", "Microsoft.NETCore.App.Ref");
            if (!Directory.Exists(packRoot))
                continue;

            var match = Directory.EnumerateDirectories(packRoot).Select(static path => new DirectoryInfo(path)).Where(directory => Directory.Exists(Path.Combine(directory.FullName, "ref", targetFramework))).OrderByDescending(static directory => VersionPrefix(directory.Name)).ThenByDescending(static directory => directory.Name, StringComparer.Ordinal).FirstOrDefault();
            if (match is not null)
                return new TestReferenceSet(id, targetFramework, Path.Combine(match.FullName, "ref", targetFramework), match.Name);
        }

        throw new InvalidOperationException($"Reference set '{id}' was not found. Run eng/test.ps1, or: dotnet run eng/tools/reference-sets.cs.");
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SharpLabNext.slnx")))
                return directory.FullName;
        }
        throw new InvalidOperationException("The SharpLabNext repository root was not found.");
    }

    private static IEnumerable<string> DotNetRoots()
    {
        var values = new[]
        {
            Environment.GetEnvironmentVariable("DOTNET_ROOT"),
            Environment.GetEnvironmentVariable("DOTNET_ROOT_X64"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
            "/usr/share/dotnet",
            "/usr/local/share/dotnet"
        };
        return values.Where(static value => !string.IsNullOrWhiteSpace(value)).Select(static value => Path.GetFullPath(value!)).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static Version VersionPrefix(string value)
    {
        var separator = value.IndexOf('-');
        var prefix = separator >= 0 ? value[..separator] : value;
        return Version.TryParse(prefix, out var version) ? version : new Version(0, 0);
    }
}
