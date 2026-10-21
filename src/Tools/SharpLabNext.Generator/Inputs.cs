using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace SharpLabNext.Generator;

internal static class RepositoryRoot
{
    public static string Find(string start)
    {
        for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SharpLabNext.slnx")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("The repository root (SharpLabNext.slnx) was not found.");
    }
}

/// <summary>
/// Resolves <c>${...}</c> references in input strings:
/// <c>${versions:a.b.0.c}</c> reads profiles/versions.json, <c>${msbuild:Name}</c> reads a Directory.Packages.props property,
/// and any other name reads a local variable. <c>|short</c> keeps 12 characters, <c>|major.minor</c> the first two version parts.
/// </summary>
internal sealed partial class Expressions(JsonNode versions, IReadOnlyDictionary<string, string> msbuild)
{
    public JsonNode Versions { get; } = versions;

    public string Resolve(string text, IReadOnlyDictionary<string, string>? locals = null, int depth = 0)
    {
        if (depth > 8)
            throw new InvalidDataException($"Expression nesting is too deep: {text}");
        return Token().Replace(text, match =>
        {
            var value = Value(match.Groups["name"].Value, locals);
            if (value.Contains("${", StringComparison.Ordinal))
                value = Resolve(value, locals, depth + 1);
            return match.Groups["format"].Success ? Format(value, match.Groups["format"].Value) : value;
        });
    }

    public JsonNode Node(string path)
    {
        JsonNode? node = Versions;
        foreach (var segment in path.Split('.'))
        {
            node = int.TryParse(segment, out var index) && node is JsonArray array ? array.ElementAtOrDefault(index) : node?[segment];
            if (node is null)
                throw new InvalidDataException($"profiles/versions.json has no '{path}'.");
        }
        return node;
    }

    private string Value(string name, IReadOnlyDictionary<string, string>? locals)
    {
        if (name.StartsWith("versions:", StringComparison.Ordinal))
            return Node(name["versions:".Length..]).GetValue<string>();
        if (name.StartsWith("msbuild:", StringComparison.Ordinal))
            return msbuild.TryGetValue(name["msbuild:".Length..], out var property) ? property : throw new InvalidDataException($"Directory.Packages.props has no property '{name["msbuild:".Length..]}'.");
        return locals is not null && locals.TryGetValue(name, out var local) ? local : throw new InvalidDataException($"Unknown variable '${{{name}}}'.");
    }

    private static string Format(string value, string format) => format switch
    {
        "short" => value.Length > 12 ? value[..12] : value,
        "major.minor" => MajorMinor().Match(value) is { Success: true } match ? match.Value : throw new InvalidDataException($"'{value}' has no major.minor version."),
        _ => throw new InvalidDataException($"Unknown expression format '{format}'.")
    };

    [GeneratedRegex(@"\$\{(?<name>[^}|]+)(\|(?<format>[^}]+))?\}")]
    private static partial Regex Token();

    [GeneratedRegex(@"^\d+\.\d+")]
    private static partial Regex MajorMinor();
}

internal static partial class MsBuildProperties
{
    /// <summary>Reads the PropertyGroup values of an MSBuild file, expanding $(Name) references between them.</summary>
    public static IReadOnlyDictionary<string, string> Read(string path)
    {
        var raw = XDocument.Load(path).Root!.Elements("PropertyGroup").SelectMany(static group => group.Elements()).ToDictionary(static element => element.Name.LocalName, static element => element.Value.Trim(), StringComparer.Ordinal);
        return raw.ToDictionary(static pair => pair.Key, pair => Expand(pair.Value, raw, 0), StringComparer.Ordinal);
    }

    private static string Expand(string value, IReadOnlyDictionary<string, string> raw, int depth) =>
        depth > 8 ? throw new InvalidDataException($"Property expansion is too deep: {value}")
            : Reference().Replace(value, match => raw.TryGetValue(match.Groups[1].Value, out var referenced) ? Expand(referenced, raw, depth + 1) : match.Value);

    [GeneratedRegex(@"\$\(([A-Za-z0-9_]+)\)")]
    private static partial Regex Reference();
}

/// <param name="Compose">Compose service keys this worker adds to the shared defaults; <c>environment</c> entries are appended to the shared ones.</param>
/// <param name="RuntimeLaunchers">Launchers for this worker's artifacts that start through a language runtime (see RuntimeLauncherDefinition).</param>
/// <param name="CompilerPins">
/// The worker checks a compiler that the image installs from profiles/versions.json: the generator writes the toolchains'
/// version and commit to profiles/generated/compiler-pins/&lt;workerId&gt;.json, which the project ships as compiler-pins.json.
/// </param>
internal sealed record WorkerDescriptor(string WorkerId, ImageDescriptor Image, JsonObject? Compose, IReadOnlyList<LanguageDescriptor>? Languages, IReadOnlyList<ToolchainDescriptor>? Toolchains, ArtifactProcessorDescriptor? ArtifactProcessor, IReadOnlyList<RuntimeLauncherDescriptor>? RuntimeLaunchers, bool CompilerPins = false)
{
    [JsonIgnore] public string Directory { get; init; } = string.Empty;

    /// <summary>The image, compose service and host name: worker-&lt;workerId&gt;.</summary>
    [JsonIgnore] public string ImageName => $"worker-{WorkerId}";

    /// <summary>The release .env prefix of the image reference and ID: SHARPLABNEXT_WORKER_&lt;WORKERID&gt;_IMAGE(_ID).</summary>
    [JsonIgnore] public string ImageVariable => $"SHARPLABNEXT_WORKER_{string.Concat(WorkerId.Select(static character => char.IsAsciiLetterOrDigit(character) ? char.ToUpperInvariant(character) : '_'))}_IMAGE";

    public static IReadOnlyList<WorkerDescriptor> LoadAll(string root)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        var files = new[] { Path.Combine(root, "src", "Workers"), Path.Combine(root, "samples", "Languages") }
            .SelectMany(static directory => System.IO.Directory.EnumerateFiles(directory, "worker*.json", SearchOption.AllDirectories))
            .Where(static path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal) && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);
        var descriptors = files.Select(path => JsonSerializer.Deserialize<WorkerDescriptor>(File.ReadAllBytes(path), options)! with { Directory = Path.GetDirectoryName(path)! }).ToArray();
        var duplicate = descriptors.GroupBy(static descriptor => descriptor.WorkerId, StringComparer.Ordinal).FirstOrDefault(static group => group.Count() > 1);
        return duplicate is null ? descriptors : throw new InvalidDataException($"Worker '{duplicate.Key}' is described more than once.");
    }
}

/// <summary>
/// How the worker image is built. <c>Project</c> (relative to the descriptor) is published on the host by eng/publish.proj. Without
/// <c>BakeTarget</c> the image is a row of the docker-bake.hcl "service" matrix, built from <c>Stage</c> of
/// deploy/docker/services.Dockerfile with <c>ReferenceSets</c> (default: every set its toolchains allow).
/// </summary>
internal sealed record ImageDescriptor(string? Project, string? Stage, string? BakeTarget, IReadOnlyList<string>? ReferenceSets);

/// <summary>A runtime launcher: the files its artifacts carry and how it starts in a CoreCLR or a Wine container.</summary>
internal sealed record RuntimeLauncherDescriptor(string Id, IReadOnlyList<RuntimeLauncherFileDescriptor> Files, RuntimeLauncherInvocation? CoreClr, RuntimeLauncherInvocation? Wine);

internal sealed record RuntimeLauncherFileDescriptor(string Role, string Path);

internal sealed record RuntimeLauncherInvocation(string Entry, string? WorkingDirectory, IReadOnlyList<string> Arguments);

internal sealed record LanguageDescriptor(
    string Id,
    string DisplayName,
    int Order,
    string SyntaxMode,
    IReadOnlyList<string> Extensions,
    string DefaultFileName,
    string DefaultSourceFile,
    string DefaultToolchainId,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string>? UnsupportedOutputIds,
    IReadOnlyList<string>? LegacyAliases);

internal sealed record ToolchainDescriptor(
    string Id,
    string DisplayName,
    string Version,
    string ReleaseTrack,
    int Order,
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> ReferenceSets,
    string DefaultReferenceSet,
    IReadOnlyList<string> ArtifactFormats,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string>? MetadataFeatureTags,
    IReadOnlyList<string>? LegacyAliases,
    IReadOnlyList<string>? PresetAliases,
    string? Commit = null);

internal sealed record ArtifactProcessorDescriptor(
    string DisplayName,
    string Version,
    IReadOnlyList<string> AcceptsArtifactFormats,
    IReadOnlyList<string> ProducesArtifactFormats,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<SharpLabNext.Catalog.ArtifactTransformationManifest>? Transformations,
    IReadOnlyList<string>? AcceptedMetadataFeatureTags,
    IReadOnlyList<string>? RequiredMetadataFeatureTags);

/// <summary>The generated files, keyed by repository-relative path with '/' separators.</summary>
internal sealed class OutputSet
{
    public static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly SortedDictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly List<string> _ownedDirectories = [];

    public IReadOnlyDictionary<string, string> Files => _files;

    /// <summary>Declares a directory whose JSON files are all generated, so stale ones are reported and removed.</summary>
    public void OwnDirectory(string path) => _ownedDirectories.Add(path);

    public void AddJson<T>(string path, T value) => Add(path, JsonSerializer.Serialize(value, JsonOptions) + "\n");

    public void Add(string path, string content)
    {
        if (!_files.TryAdd(path, content.ReplaceLineEndings("\n")))
            throw new InvalidOperationException($"'{path}' is generated twice.");
    }

    public IReadOnlyList<string> Compare(string root)
    {
        var stale = _files.Where(file => !File.Exists(Full(root, file.Key)) || File.ReadAllText(Full(root, file.Key)).ReplaceLineEndings("\n") != file.Value).Select(static file => file.Key).ToList();
        stale.AddRange(Orphans(root));
        return stale;
    }

    public void Write(string root)
    {
        foreach (var orphan in Orphans(root))
            File.Delete(Full(root, orphan));
        foreach (var (path, content) in _files)
        {
            var full = Full(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (!File.Exists(full) || File.ReadAllText(full).ReplaceLineEndings("\n") != content)
                File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    private IEnumerable<string> Orphans(string root) =>
        _ownedDirectories.Where(directory => Directory.Exists(Full(root, directory)))
            .SelectMany(directory => Directory.EnumerateFiles(Full(root, directory), "*.json").Select(file => $"{directory}/{Path.GetFileName(file)}"))
            .Where(path => !_files.ContainsKey(path));

    private static string Full(string root, string path) => Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower));
        return options;
    }
}
