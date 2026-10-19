using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SharpLabNext.Contracts;

namespace SharpLabNext.WorkerHost;

/// <summary>A directory of reference assemblies described by its reference-set.json.</summary>
public sealed record ReferenceSet(string Id, string TargetFramework, string Version, string Path)
{
    public ReferenceSetInfo Info => new(Id, TargetFramework, Version);

    public IReadOnlyList<string> AssemblyPaths => Directory.GetFiles(Path, "*.dll").Order(StringComparer.Ordinal).ToArray();
}

/// <summary>
/// Discovers the reference sets materialized by eng/tools/reference-sets.cs (or by a worker image).
/// Every immediate subdirectory of the root that contains reference-set.json is one set.
/// </summary>
public static class ReferenceSetDirectory
{
    public const string DescriptorFileName = "reference-set.json";
    public const string DefaultRoot = "/reference-sets";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Reads <c>ReferenceSets:Root</c>, resolved against <paramref name="contentRoot"/>.</summary>
    public static string ResolveRoot(IConfiguration configuration, string contentRoot) =>
        System.IO.Path.GetFullPath(configuration["ReferenceSets:Root"] ?? DefaultRoot, contentRoot);

    /// <summary>
    /// Discovers the sets under <c>ReferenceSets:Root</c>, then adds explicitly configured ones
    /// (<c>ReferenceSets:&lt;id&gt;:Path/TargetFramework/FrameworkVersion</c>, used by development and tests).
    /// </summary>
    public static IReadOnlyList<ReferenceSet> Load(IConfiguration configuration, string contentRoot)
    {
        var sets = Discover(ResolveRoot(configuration, contentRoot)).ToDictionary(static set => set.Id, StringComparer.Ordinal);
        foreach (var section in configuration.GetSection("ReferenceSets").GetChildren().Where(static section => section["Path"] is not null))
        {
            var path = System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(section["Path"]!), contentRoot);
            // A configured directory with its own descriptor only needs the path.
            var described = File.Exists(System.IO.Path.Combine(path, DescriptorFileName)) ? Load(path) : null;
            var targetFramework = section["TargetFramework"] ?? described?.TargetFramework ?? throw new InvalidOperationException($"ReferenceSets:{section.Key}:TargetFramework is required.");
            var version = section["FrameworkVersion"] ?? described?.Version ?? throw new InvalidOperationException($"ReferenceSets:{section.Key}:FrameworkVersion is required.");
            sets[section.Key] = new ReferenceSet(section.Key, targetFramework, version, path);
        }
        return sets.Values.OrderBy(static set => set.Id, StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyList<ReferenceSet> Discover(string root)
    {
        if (!Directory.Exists(root))
            return [];
        return Directory.EnumerateDirectories(root).Where(static directory => File.Exists(System.IO.Path.Combine(directory, DescriptorFileName))).Select(Load).OrderBy(static set => set.Id, StringComparer.Ordinal).ToArray();
    }

    public static ReferenceSet Load(string directory)
    {
        using var stream = File.OpenRead(System.IO.Path.Combine(directory, DescriptorFileName));
        var descriptor = JsonSerializer.Deserialize<Descriptor>(stream, JsonOptions) ?? throw new InvalidDataException($"{directory}: {DescriptorFileName} is empty.");
        if (string.IsNullOrWhiteSpace(descriptor.Id) || string.IsNullOrWhiteSpace(descriptor.TargetFramework) || string.IsNullOrWhiteSpace(descriptor.Version))
            throw new InvalidDataException($"{directory}: {DescriptorFileName} must declare id, targetFramework and version.");
        return new ReferenceSet(descriptor.Id, descriptor.TargetFramework, descriptor.Version, System.IO.Path.GetFullPath(directory));
    }

    private sealed record Descriptor(string? Id, string? TargetFramework, string? Version);
}
