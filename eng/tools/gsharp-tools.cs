#:property TargetFramework=net10.0
#:property RestorePackagesWithLockFile=false

// Builds the pinned G# compilers and language servers the G# worker tests run (the worker image builds the same commits):
// every profiles/versions.json toolchains.gsharp row is downloaded once, checked against its SHA-256 and built into
// <source-cache>/gsharp-v<version>/out/bin/Release/{Compiler,LanguageServer}.
// Usage: dotnet run eng/tools/gsharp-tools.cs -- <versions.json> <download-cache> <source-cache>

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

if (args.Length != 3)
{
    Console.Error.WriteLine("Usage: dotnet run eng/tools/gsharp-tools.cs -- <versions.json> <download-cache> <source-cache>");
    return 64;
}

var (versionsPath, downloads, sourceCache) = (Path.GetFullPath(args[0]), Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
var toolchains = JsonNode.Parse(File.ReadAllText(versionsPath))!["toolchains"]!["gsharp"]!.AsArray();
using var http = new HttpClient();
foreach (var toolchain in toolchains)
{
    var (version, repo, commit, sha256) = ((string)toolchain!["version"]!, (string)toolchain["repo"]!, (string)toolchain["commit"]!, (string)toolchain["sha256"]!);
    var source = Path.Combine(sourceCache, $"gsharp-v{version}");
    var output = Path.Combine(source, "out", "bin", "Release");
    if (File.Exists(Path.Combine(output, "Compiler", "gsc.dll")) && File.Exists(Path.Combine(output, "LanguageServer", "GSharp.LanguageServer.dll")))
        continue;

    var archive = Path.Combine(downloads, $"gsharp-{commit}.tar.gz");
    if (!File.Exists(archive))
    {
        Directory.CreateDirectory(downloads);
        await using var download = await http.GetStreamAsync($"https://codeload.github.com/{repo}/tar.gz/{commit}");
        await using var file = File.Create(archive);
        await download.CopyToAsync(file);
    }
    await using (var file = File.OpenRead(archive))
    {
        if (!Convert.ToHexString(await SHA256.HashDataAsync(file)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"{archive} does not match the pinned G# v{version} SHA-256.");
    }

    Directory.CreateDirectory(source);
    Run("tar", "-xzf", archive, "-C", source, "--strip-components=1");
    foreach (var project in new[] { "src/Compiler/Compiler.csproj", "src/LanguageServer/LanguageServer.csproj" })
    {
        Run("dotnet", "restore", Path.Combine(source, project), "--configfile", Path.Combine(source, "nuget.config"));
        Run("dotnet", "build", Path.Combine(source, project), "-c", "Release", "--no-restore", $"/p:SourceRevisionId={commit}", $"/p:Version={version}");
    }
}
return 0;

static void Run(string fileName, params string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo(fileName, arguments) { UseShellExecute = false })!;
    process.WaitForExit();
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"{fileName} {string.Join(' ', arguments)} failed with exit code {process.ExitCode}.");
}
