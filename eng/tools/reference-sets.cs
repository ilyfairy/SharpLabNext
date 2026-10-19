#:property TargetFramework=net10.0
#:property RestorePackagesWithLockFile=false

// Materializes every NuGet-sourced reference set listed in profiles/versions.json into
// <output>/<id>/ with a reference-set.json descriptor. Workers discover these directories.
// Usage: dotnet run eng/tools/reference-sets.cs -- <versions.json> <runtime-api.dll> <output> <download-cache>

using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

if (args.Length != 4)
{
    Console.Error.WriteLine("Usage: reference-sets.cs <versions.json> <SharpLab.Runtime.dll> <output> <download-cache>");
    return 64;
}

var (versionsPath, runtimeApiPath, outputRoot, cacheRoot) = (args[0], args[1], args[2], args[3]);
var versions = JsonNode.Parse(File.ReadAllText(versionsPath))!.AsObject();
using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
var count = 0;

foreach (var row in versions["dotnet"]!.AsArray().Select(static node => node!.AsObject()))
{
    var refPack = row["refPack"]!.AsObject();
    var tfm = (string)row["tfm"]!;
    var archive = await DownloadAsync(refPack);
    var output = Prepare((string)refPack["id"]!);
    ExtractTopLevel(archive, $"ref/{tfm}/", output);
    // SharpLab.Runtime targets netstandard2.1, which CoreCLR supports from 3.0 on.
    if (!tfm.StartsWith("netcoreapp2.", StringComparison.Ordinal))
        File.Copy(runtimeApiPath, Path.Combine(output, "SharpLab.Runtime.dll"));
    Finish(output, (string)refPack["id"]!, tfm, (string)refPack["version"]!);
}

var netfx = versions["netfx"]!.AsArray().Select(static node => node!.AsObject()).ToDictionary(static row => (string)row["id"]!);
foreach (var row in netfx.Values)
{
    var tfm = (string)row["tfm"]!;
    if (row["refPack"] is JsonObject refPack)
    {
        var output = Prepare((string)refPack["id"]!);
        ExtractTopLevel(await DownloadAsync(refPack), FrameworkRoot(row), output, flattenFacades: true);
        Finish(output, (string)refPack["id"]!, tfm, (string)refPack["version"]!);
        continue;
    }

    // .NET Framework 3.0 has no reference package: it is 2.0 plus the 3.0.0.0 assemblies shipped with 3.5.
    var union = row["refUnion"]!.AsObject();
    var unionOutput = Prepare((string)union["id"]!);
    var baseRow = netfx[(string)union["base"]!];
    var extensionRow = netfx[(string)union["extension"]!];
    ExtractTopLevel(await DownloadAsync(baseRow["refPack"]!.AsObject()), FrameworkRoot(baseRow), unionOutput, flattenFacades: true);
    ExtractTopLevel(await DownloadAsync(extensionRow["refPack"]!.AsObject()), FrameworkRoot(extensionRow), unionOutput, flattenFacades: true, filter: static entry => ReadAssemblyVersion(entry) == new Version(3, 0, 0, 0));
    Finish(unionOutput, (string)union["id"]!, tfm, "union");
}

Console.WriteLine($"Materialized {count} reference sets in {outputRoot}.");
return 0;

string Prepare(string id)
{
    var path = Path.Combine(outputRoot, id);
    if (Directory.Exists(path))
        Directory.Delete(path, recursive: true);
    Directory.CreateDirectory(path);
    return path;
}

void Finish(string path, string id, string tfm, string version)
{
    var mscorlib = Path.Combine(path, "mscorlib.dll");
    var systemRuntime = Path.Combine(path, "System.Runtime.dll");
    if (!File.Exists(mscorlib) && !File.Exists(systemRuntime))
        throw new InvalidDataException($"Reference set '{id}' contains neither mscorlib.dll nor System.Runtime.dll.");
    var descriptor = new JsonObject { ["id"] = id, ["targetFramework"] = tfm, ["version"] = version };
    File.WriteAllText(Path.Combine(path, "reference-set.json"), descriptor.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    count++;
}

static string FrameworkRoot(JsonObject row) => $"build/.NETFramework/v{(string)row["version"]!}/";

async Task<string> DownloadAsync(JsonObject refPack)
{
    var package = ((string)refPack["package"]!).ToLowerInvariant();
    var version = (string)refPack["version"]!;
    var sha512 = (string)refPack["sha512"]!;
    var path = Path.Combine(cacheRoot, $"{package}.{version}.nupkg");
    if (File.Exists(path) && await Sha512Async(path) == sha512)
        return path;

    Directory.CreateDirectory(cacheRoot);
    var url = $"https://api.nuget.org/v3-flatcontainer/{package}/{version}/{package}.{version}.nupkg";
    var temporary = path + ".download";
    await using (var input = await http.GetStreamAsync(url))
    await using (var file = File.Create(temporary))
        await input.CopyToAsync(file);
    var actual = await Sha512Async(temporary);
    if (actual != sha512)
        throw new InvalidDataException($"{url} has SHA-512 {actual}, expected {sha512}.");
    File.Move(temporary, path, overwrite: true);
    return path;
}

static async Task<string> Sha512Async(string path)
{
    await using var stream = File.OpenRead(path);
    return Convert.ToHexStringLower(await SHA512.HashDataAsync(stream));
}

static void ExtractTopLevel(string archive, string prefix, string output, bool flattenFacades = false, Func<ZipArchiveEntry, bool>? filter = null)
{
    using var zip = ZipFile.OpenRead(archive);
    foreach (var entry in zip.Entries)
    {
        if (!entry.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            continue;
        var relative = entry.FullName[prefix.Length..];
        if (flattenFacades && relative.StartsWith("Facades/", StringComparison.OrdinalIgnoreCase))
            relative = relative["Facades/".Length..];
        if (relative.Contains('/') || (filter is not null && !filter(entry)))
            continue;
        var target = Path.Combine(output, relative);
        if (!File.Exists(target))
            entry.ExtractToFile(target);
    }
}

static Version? ReadAssemblyVersion(ZipArchiveEntry entry)
{
    using var stream = new MemoryStream();
    using (var input = entry.Open())
        input.CopyTo(stream);
    stream.Position = 0;
    using var pe = new PEReader(stream);
    return pe.HasMetadata && pe.GetMetadataReader() is { IsAssembly: true } metadata ? metadata.GetAssemblyDefinition().Version : null;
}
