#:property TargetFramework=net10.0
#:property RestorePackagesWithLockFile=false

// Writes a deployable release directory for the images docker-bake.hcl built with PREFIX and TAG:
//   compose.yaml               deploy/compose.yaml
//   .env                       every image reference and its local image ID, pinned for compose and the Gateway
//   runtime-profiles/*.json    profiles/runtimes with image references and IDs filled in (mounted by the Supervisor)
//   sharplabnext-runtime-job-v1.apparmor   the optional host AppArmor policy (deploy/security/README.md)
//   secrets/internal-service-token         a new random token for this release (never the repository's public test token)
// Usage: dotnet run eng/tools/write-release.cs -- <repository root> <image prefix> <tag> <output directory>
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args.Length != 4)
{
    Console.Error.WriteLine("Usage: dotnet run eng/tools/write-release.cs -- <repository root> <image prefix> <tag> <output directory>");
    return 64;
}

var (root, prefix, tag, output) = (Path.GetFullPath(args[0]), args[1], args[2], Path.GetFullPath(args[3]));
if (Directory.Exists(output))
    throw new IOException($"The release directory already exists: {output}");
Directory.CreateDirectory(Path.Combine(output, "runtime-profiles"));

// Compose names every image as ${SHARPLABNEXT_<NAME>_IMAGE:-sharplabnext/<image>:content}; the image ID variable is <NAME>_IMAGE_ID.
var compose = File.ReadAllText(Path.Combine(root, "deploy", "compose.yaml"));
// Services verify each other against the Catalog's release ID, which is independent of the image tag.
var releaseId = (string)JsonNode.Parse(File.ReadAllText(Path.Combine(root, "profiles", "catalog", "catalog.json")))!["releaseId"]!;
var environment = new List<string> { $"SHARPLABNEXT_RELEASE_ID={releaseId}", "SHARPLABNEXT_RUNTIME_PROFILES_PATH=./runtime-profiles" };
foreach (var match in Regex.Matches(compose, @"\$\{(?<variable>SHARPLABNEXT_[A-Z0-9_]+)_IMAGE:-sharplabnext/(?<image>[a-z0-9.-]+):content\}").DistinctBy(static match => match.Groups["variable"].Value))
{
    var reference = $"{prefix}/{match.Groups["image"].Value}:{tag}";
    environment.Add($"{match.Groups["variable"].Value}_IMAGE={reference}");
    environment.Add($"{match.Groups["variable"].Value}_IMAGE_ID={ImageId(reference)}");
}
File.WriteAllText(Path.Combine(output, "compose.yaml"), compose);
File.WriteAllLines(Path.Combine(output, ".env"), environment);
File.Copy(Path.Combine(root, "deploy", "github-oauth-client-secret.disabled"), Path.Combine(output, "github-oauth-client-secret.disabled"));
File.Copy(Path.Combine(root, "deploy", "security", "sharplabnext-runtime-job-v1.apparmor"), Path.Combine(output, "sharplabnext-runtime-job-v1.apparmor"));

var options = new JsonSerializerOptions { WriteIndented = true };
foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "profiles", "runtimes"), "*.json").Order(StringComparer.Ordinal))
{
    var profile = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    var image = (string)profile["image"]!;
    var reference = $"{prefix}/{image[(image.LastIndexOf('/') + 1)..image.LastIndexOf(':')]}:{tag}";
    profile["image"] = reference;
    profile["runtimeImageId"] = ImageId(reference);
    File.WriteAllText(Path.Combine(output, "runtime-profiles", Path.GetFileName(path)), profile.ToJsonString(options) + "\n");
}

Directory.CreateDirectory(Path.Combine(output, "secrets"));
File.WriteAllText(Path.Combine(output, "secrets", "internal-service-token"), Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) + "\n");

Console.WriteLine($"Release {tag} written to {output} with a new internal service token in secrets/. Start it with: docker compose up -d");
return 0;

static string ImageId(string reference)
{
    using var process = Process.Start(new ProcessStartInfo("docker", ["image", "inspect", "--format", "{{.Id}}", reference]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
    var id = process.StandardOutput.ReadToEnd().Trim();
    process.WaitForExit();
    if (process.ExitCode != 0 || !Regex.IsMatch(id, "^sha256:[0-9a-f]{64}$"))
        throw new InvalidOperationException($"Image {reference} was not built: {process.StandardError.ReadToEnd().Trim()}");
    return id;
}
