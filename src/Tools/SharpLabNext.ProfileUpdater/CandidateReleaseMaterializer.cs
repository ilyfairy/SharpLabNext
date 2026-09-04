using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using SharpLabNext.Catalog;

namespace SharpLabNext.ProfileUpdater;

public sealed record CandidateReleaseMaterial(
    string WorkspaceRoot,
    string LockPath,
    string CatalogPath,
    string VersionsPath,
    IReadOnlyList<CandidateRuntimeProfileMaterial> RuntimeProfiles,
    IReadOnlyList<CandidateReferenceSetConfigurationMaterial> ReferenceSetConfigurations,
    string ValidationComposePath,
    string ValidationEndpointsPath);

public sealed record CandidateRuntimeProfileMaterial(string Id, string RelativePath, string Path);

public sealed record CandidateReferenceSetConfigurationMaterial(string RelativePath, string Path);

public static class CandidateReleaseMaterializer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NewLine = "\n",
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async Task<CandidateReleaseMaterial> WriteAsync(string workspaceRoot, CatalogDocument catalogTemplate, ReleaseLockDocument candidate, string candidateDigest, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var material = Locate(workspaceRoot);
        var catalog = CreateCatalog(catalogTemplate, candidate, candidateDigest);
        ValidateIdentityClosure(candidate, catalog);
        await AtomicFile.WriteAllBytesAsync(material.LockPath, Serialize(candidate), cancellationToken);
        await AtomicFile.WriteAllBytesAsync(material.CatalogPath, Serialize(catalog), cancellationToken);
        await AtomicFile.WriteAllBytesAsync(material.VersionsPath, Encoding.UTF8.GetBytes(CreateVersionsProps(candidate)), cancellationToken);
        foreach (var runtimeProfile in material.RuntimeProfiles)
        {
            var template = await File.ReadAllTextAsync(runtimeProfile.Path, cancellationToken);
            await AtomicFile.WriteAllBytesAsync(runtimeProfile.Path, Encoding.UTF8.GetBytes(CreateRuntimeProfile(template, runtimeProfile.Id, candidate)), cancellationToken);
        }
        foreach (var configuration in material.ReferenceSetConfigurations)
        {
            var template = await File.ReadAllTextAsync(configuration.Path, cancellationToken);
            await AtomicFile.WriteAllBytesAsync(configuration.Path, Encoding.UTF8.GetBytes(CreateReferenceSetConfiguration(template, configuration.RelativePath, candidate)), cancellationToken);
        }
        var validation = CreateValidationEndpoints(candidateDigest, catalog, Path.Combine(workspaceRoot, "deploy", "images.json"));
        await AtomicFile.WriteAllBytesAsync(material.ValidationComposePath, Encoding.UTF8.GetBytes(CreateValidationCompose(validation, candidateDigest)), cancellationToken);
        await AtomicFile.WriteAllBytesAsync(material.ValidationEndpointsPath, Serialize(validation), cancellationToken);
        return material;
    }

    public static CandidateReleaseMaterial Locate(string workspaceRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        var root = Path.GetFullPath(workspaceRoot);
        return new CandidateReleaseMaterial(root, Path.Combine(root, "profiles", "lock.json"), Path.Combine(root, "profiles", "catalog", "catalog.json"), Path.Combine(root, "profiles", "versions.props"), DiscoverRuntimeProfiles(root), DiscoverReferenceSetConfigurations(root), Path.Combine(root, "artifacts", "profile-candidate", "compose.validation.yaml"), Path.Combine(root, "artifacts", "profile-candidate", "endpoints.json"));
    }

    public static CatalogDocument CreateCatalog(CatalogDocument template, ReleaseLockDocument candidate, string candidateDigest)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(candidate);
        var toolchains = template.Toolchains.Select(toolchain =>
        {
            if (!candidate.Components.TryGetValue(toolchain.Id, out var component))
                return toolchain;
            RequireKind(component, toolchain.Id, "toolchain");
            return MaterializeToolchain(toolchain, component);
        }).ToArray();
        var referenceSets = template.ReferenceSets.Select(referenceSet =>
        {
            if (!candidate.Components.TryGetValue(referenceSet.Id, out var component))
                return referenceSet;
            RequireKind(component, referenceSet.Id, "reference-set");
            return referenceSet with { DisplayName = UpdateReferenceDisplayName(referenceSet, component), Digest = ReferenceSetIdentityResolver.ResolveLockedDigest(component, referenceSet.Id) };
        }).ToArray();
        var runtimes = template.Runtimes.Select(runtime =>
        {
            if (!candidate.Components.TryGetValue(runtime.Id, out var component))
                return runtime;
            RequireKind(component, runtime.Id, "runtime");
            return MaterializeRuntime(runtime, component);
        }).ToArray();
        var processors = template.ArtifactProcessors.Select(processor =>
        {
            if (!candidate.Components.TryGetValue(processor.Id, out var component))
                return processor;
            RequireKind(component, processor.Id, "artifact-processor");
            return MaterializeArtifactProcessor(processor, component);
        }).ToArray();

        return template with { Revision = $"{candidate.ReleaseId}-h{DigestHex(candidateDigest)[..12]}", ReleaseId = candidate.ReleaseId, Toolchains = toolchains, ReferenceSets = referenceSets, Runtimes = runtimes, ArtifactProcessors = processors };
    }

    private static ToolchainManifest MaterializeToolchain(ToolchainManifest template, LockedComponent component) =>
        template with { DisplayName = UpdateDisplayName(template.DisplayName, template.ResolvedVersion, component.ResolvedVersion, component.Commit), ResolvedVersion = component.ResolvedVersion };

    private static RuntimeManifest MaterializeRuntime(RuntimeManifest template, LockedComponent component) =>
        template with { DisplayName = UpdateRuntimeDisplayName(template, component), ResolvedVersion = component.ResolvedVersion, RuntimeCommit = component.Commit ?? template.RuntimeCommit, JitVersion = component.JitCommit is null ? template.JitVersion : component.ResolvedVersion, JitCommit = component.JitCommit ?? template.JitCommit, RuntimeImageId = component.ImageId ?? template.RuntimeImageId };

    private static ArtifactProcessorManifest MaterializeArtifactProcessor(ArtifactProcessorManifest template, LockedComponent component) =>
        template with { DisplayName = UpdateDisplayName(template.DisplayName, template.ResolvedVersion, component.ResolvedVersion, component.Commit), ResolvedVersion = component.ResolvedVersion };

    private static string UpdateReferenceDisplayName(ReferenceSetManifest template, LockedComponent component)
    {
        var versionDisplay = template.DisplayName.Length > 0 && (char.IsAsciiDigit(template.DisplayName[0]) || template.DisplayName.StartsWith(".NET ", StringComparison.Ordinal) && template.DisplayName.Contains(" / ", StringComparison.Ordinal));
        if (!versionDisplay)
            return UpdateDisplayName(template.DisplayName, template.Digest, component.ResolvedVersion, component.Commit);
        if (template.TargetFramework.StartsWith("net", StringComparison.Ordinal) && template.TargetFramework.Length > 3 && char.IsAsciiDigit(template.TargetFramework[3]))
        {
            var framework = string.Concat(template.TargetFramework[3..].TakeWhile(char.IsAsciiDigit));
            if (int.TryParse(framework, out var version) && !framework.StartsWith('4') && version >= 5)
                return $".NET {(component.ResolvedVersion.Contains("preview", StringComparison.OrdinalIgnoreCase) ? "Main" : version.ToString(CultureInfo.InvariantCulture))}";
            if (template.DisplayName.All(static character => char.IsAsciiDigit(character) || character == '.'))
            {
                var frameworkVersion = framework.Length == 2 ? framework.Insert(1, ".") : framework.Length == 3 ? framework.Insert(2, ".") : framework;
                return $".NET Framework {frameworkVersion}";
            }
        }
        return UpdateDisplayName(template.DisplayName, template.Digest, component.ResolvedVersion, component.Commit);
    }

    private static string UpdateRuntimeDisplayName(RuntimeManifest template, LockedComponent component)
    {
        if (template.DisplayName.StartsWith(".NET ", StringComparison.Ordinal) && template.DisplayName.Contains(" / Linux ", StringComparison.Ordinal))
        {
            var major = component.ResolvedVersion.Split('.', 2)[0];
            return template.SupportStatus == "preview" ? ".NET Main" : $".NET {major}";
        }
        return UpdateDisplayName(template.DisplayName, template.ResolvedVersion, component.ResolvedVersion, component.Commit);
    }

    private static string UpdateDisplayName(string displayName, string oldVersion, string newVersion, string? commit)
    {
        var result = string.IsNullOrEmpty(oldVersion) ? displayName : displayName.Replace(oldVersion, newVersion, StringComparison.Ordinal);
        if (commit is not null)
        {
            var open = result.LastIndexOf('(');
            var close = result.LastIndexOf(')');
            if (open >= 0 && close > open)
                result = result[..(open + 1)] + commit[..Math.Min(12, commit.Length)] + result[close..];
        }
        return result;
    }

    private static void RequireKind(LockedComponent component, string id, string kind)
    {
        if (!string.Equals(component.Kind, kind, StringComparison.Ordinal))
            throw new ProfileUpdateValidationException($"Candidate lock component '{id}' must have kind '{kind}', actual '{component.Kind}'.");
    }

    public static string CreateVersionsProps(ReleaseLockDocument candidate)
    {
        var roslynMain = Component(candidate, "roslyn-main");
        var constGenericsIlSpy = Component(candidate, "const-generics-ilspy-source");
        var constGenericsRuntime = Component(candidate, "const-generics-runtime-source");
        var constGenericsVerificationRevision = ConstGenericsVerificationRevision(candidate, constGenericsIlSpy, constGenericsRuntime);
        var properties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RoslynStableVersion"] = Version(candidate, "roslyn-stable"),
            ["RoslynMainVersion"] = roslynMain.ResolvedVersion,
            ["RoslynMainCommit"] = RequiredCommit(roslynMain, "roslyn-main"),
            ["RoslynMainArchiveUrl"] = Required(roslynMain.SourceUri, "roslyn-main.sourceUri"),
            ["RoslynMainArchiveSha256"] = DigestHex(Required(roslynMain.Digest, "roslyn-main.digest")),
            ["FSharpCompilerServiceVersion"] = Version(candidate, "fsharp-stable"),
            ["FSharpCoreVersion"] = Version(candidate, "fsharp-core"),
            ["PeachPieVersion"] = Version(candidate, "peachpie-stable"),
            ["PeachPieCommit"] = RequiredCommit(Component(candidate, "peachpie-stable"), "peachpie-stable"),
            ["DotclVersion"] = Version(candidate, "dotcl-stable"),
            ["DotclCommit"] = RequiredCommit(Component(candidate, "dotcl-stable"), "dotcl-stable"),
            ["ILSpyVersion"] = Version(candidate, "ilspy"),
            ["ILVerificationVersion"] = Version(candidate, "dotnet-ilverify"),
            ["MobiusILAsmVersion"] = Version(candidate, "mobius-ilasm-stable"),
            ["DotNet10RuntimeVersion"] = Version(candidate, "dotnet-10-linux-x64"),
            ["DotNet10RuntimeCommit"] = RequiredCommit(Component(candidate, "dotnet-10-linux-x64"), "dotnet-10-linux-x64"),
            ["DotNet10JitCommit"] = RequiredJitCommit(Component(candidate, "dotnet-10-linux-x64"), "dotnet-10-linux-x64"),
            ["DotNet11RuntimeVersion"] = Version(candidate, "dotnet-11-preview-linux-x64"),
            ["DotNet11RuntimeCommit"] = RequiredCommit(Component(candidate, "dotnet-11-preview-linux-x64"), "dotnet-11-preview-linux-x64"),
            ["DotNet11JitCommit"] = RequiredJitCommit(Component(candidate, "dotnet-11-preview-linux-x64"), "dotnet-11-preview-linux-x64"),
            ["Net10ReferencePackVersion"] = Version(candidate, "net10-ref"),
            ["Net11ReferencePackVersion"] = Version(candidate, "net11-preview-ref"),
            ["ConstGenericsIlSpyCommit"] = RequiredCommit(constGenericsIlSpy, "const-generics-ilspy-source"),
            ["ConstGenericsRuntimeCommit"] = RequiredCommit(constGenericsRuntime, "const-generics-runtime-source"),
            ["ConstGenericsReferenceVersion"] = Version(candidate, "const-generics-ref"),
            ["ConstGenericsIlSpyProcessorVersion"] = "$(ConstGenericsIlSpyCommit)",
            ["ConstGenericsVerificationProcessorVersion"] =
                $"$(ConstGenericsRuntimeCommit)+{constGenericsVerificationRevision}"
        };
        var document = new XDocument(new XElement("Project", new XElement("PropertyGroup", properties.Select(pair => new XElement(pair.Key, pair.Value)))));
        var settings = new XmlWriterSettings { Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), Indent = true, OmitXmlDeclaration = true, NewLineChars = "\n", NewLineHandling = NewLineHandling.Replace };
        var builder = new StringBuilder();
        using (var writer = XmlWriter.Create(builder, settings))
            document.Save(writer);
        return builder.Append('\n').ToString();
    }

    public static string CreateRuntimeProfile(string templateJson, string expectedId, ReleaseLockDocument candidate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedId);
        ArgumentNullException.ThrowIfNull(candidate);
        var profile = JsonNode.Parse(templateJson) as JsonObject ?? throw new ProfileUpdateValidationException($"Runtime profile '{expectedId}' must be a JSON object.");
        var id = RequiredJsonString(profile, "id", expectedId);
        if (!string.Equals(id, expectedId, StringComparison.Ordinal))
        {
            throw new ProfileUpdateValidationException($"Runtime profile '{expectedId}' contains unexpected ID '{id}'.");
        }

        var runtime = Component(candidate, id);
        if (!string.Equals(runtime.Kind, "runtime", StringComparison.Ordinal))
        {
            throw new ProfileUpdateValidationException($"Candidate lock component '{id}' must have kind 'runtime', actual '{runtime.Kind}'.");
        }
        var runtimeVersion = Required(runtime.ResolvedVersion, $"{id}.resolvedVersion");
        var image = RetagImage(RequiredJsonString(profile, "image", id), candidate.ReleaseId);
        profile["image"] = image;
        profile["runtimeVersion"] = runtimeVersion;
        if (!string.IsNullOrWhiteSpace(runtime.Commit))
            profile["runtimeCommit"] = runtime.Commit;
        if (!string.IsNullOrWhiteSpace(runtime.JitCommit))
        {
            profile["jitVersion"] = runtimeVersion;
            profile["jitCommit"] = runtime.JitCommit;
        }
        profile["runtimeImageId"] = image;
        UpdateCoreClrFrameworkVersion(profile, runtimeVersion);
        return profile.ToJsonString(JsonOptions) + "\n";
    }

    private static string CreateReferenceSetConfiguration(string templateJson, string relativePath, ReleaseLockDocument candidate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(candidate);
        var document = JsonNode.Parse(templateJson) as JsonObject ?? throw new ProfileUpdateValidationException($"Reference-set configuration '{relativePath}' must be a JSON object.");
        var referenceSets = document["ReferenceSets"] as JsonObject ?? throw new ProfileUpdateValidationException($"Reference-set configuration '{relativePath}' must contain a ReferenceSets object.");

        foreach (var (referenceSetId, value) in referenceSets)
        {
            if (value is not JsonObject definition)
            {
                throw new ProfileUpdateValidationException($"Reference-set configuration '{relativePath}' entry '{referenceSetId}' must be an object.");
            }

            var component = Component(candidate, referenceSetId);
            if (!string.Equals(component.Kind, "reference-set", StringComparison.Ordinal))
            {
                throw new ProfileUpdateValidationException($"Candidate lock component '{referenceSetId}' must have kind 'reference-set', actual '{component.Kind}'.");
            }
            definition["FrameworkVersion"] = Required(component.ResolvedVersion, $"{referenceSetId}.resolvedVersion");
            if (definition.ContainsKey("Digest"))
            {
                definition["Digest"] = ReferenceSetIdentityResolver.ResolveLockedDigest(component, referenceSetId);
            }
        }

        return document.ToJsonString(JsonOptions) + "\n";
    }

    private static List<CandidateRuntimeProfileMaterial> DiscoverRuntimeProfiles(string workspaceRoot)
    {
        var runtimeDirectory = Path.Combine(workspaceRoot, "profiles", "runtimes");
        if (!Directory.Exists(runtimeDirectory))
        {
            throw new ProfileUpdateValidationException($"Runtime profile directory '{runtimeDirectory}' does not exist.");
        }

        var profiles = new List<CandidateRuntimeProfileMaterial>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(runtimeDirectory, "*.json", SearchOption.TopDirectoryOnly).OrderBy(static path => Path.GetFileName(path), StringComparer.Ordinal))
        {
            JsonObject profile;
            try
            {
                profile = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException("The root value is not an object.");
            }
            catch (JsonException exception)
            {
                throw new ProfileUpdateValidationException($"Runtime profile '{path}' is invalid JSON: {exception.Message}");
            }

            var id = RequiredJsonString(profile, "id", Path.GetFileName(path));
            var fileId = Path.GetFileNameWithoutExtension(path);
            if (!string.Equals(id, fileId, StringComparison.Ordinal))
            {
                throw new ProfileUpdateValidationException($"Runtime profile file '{Path.GetFileName(path)}' contains ID '{id}'.");
            }
            if (!ids.Add(id))
                throw new ProfileUpdateValidationException($"Runtime profile ID '{id}' is duplicated.");

            profiles.Add(new CandidateRuntimeProfileMaterial(id, Path.Combine("profiles", "runtimes", Path.GetFileName(path)), Path.GetFullPath(path)));
        }

        if (profiles.Count == 0)
            throw new ProfileUpdateValidationException("No active runtime profiles were found.");
        return profiles;
    }

    private static List<CandidateReferenceSetConfigurationMaterial> DiscoverReferenceSetConfigurations(string workspaceRoot)
    {
        var configurations = new List<CandidateReferenceSetConfigurationMaterial>();
        foreach (var relativeRoot in new[] { Path.Combine("src", "Workers"), "samples" })
        {
            var searchRoot = Path.Combine(workspaceRoot, relativeRoot);
            if (!Directory.Exists(searchRoot))
                continue;

            foreach (var path in Directory.EnumerateFiles(searchRoot, "appsettings.json", SearchOption.AllDirectories))
            {
                var relativePath = Path.GetRelativePath(workspaceRoot, path);
                if (IsGeneratedPath(relativePath))
                    continue;

                JsonObject document;
                try
                {
                    document = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException("The root value is not an object.");
                }
                catch (JsonException exception)
                {
                    throw new ProfileUpdateValidationException($"Worker configuration '{relativePath}' is invalid JSON: {exception.Message}");
                }

                if (document["ReferenceSets"] is null)
                    continue;
                if (document["ReferenceSets"] is not JsonObject)
                {
                    throw new ProfileUpdateValidationException($"Worker configuration '{relativePath}' must contain a ReferenceSets object.");
                }
                configurations.Add(new CandidateReferenceSetConfigurationMaterial(relativePath, Path.GetFullPath(path)));
            }
        }

        return configurations.OrderBy(static configuration => configuration.RelativePath, StringComparer.Ordinal).ToList();
    }

    private static bool IsGeneratedPath(string relativePath)
    {
        var segments = relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(static segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase) || segment.Equals("obj", StringComparison.OrdinalIgnoreCase) || segment.Equals(".tmp", StringComparison.OrdinalIgnoreCase) || segment.Equals("_tmp", StringComparison.OrdinalIgnoreCase) || segment.Equals("artifacts", StringComparison.OrdinalIgnoreCase) || segment.Equals("generated", StringComparison.OrdinalIgnoreCase));
    }

    private static void UpdateCoreClrFrameworkVersion(JsonObject profile, string runtimeVersion)
    {
        if (profile["acceptedFrameworks"] is not JsonArray frameworks)
            return;

        foreach (var framework in frameworks.OfType<JsonObject>())
        {
            if (framework["name"] is JsonValue name && name.TryGetValue<string>(out var value) && string.Equals(value, "Microsoft.NETCore.App", StringComparison.Ordinal) && framework.ContainsKey("exactVersion"))
            {
                framework["exactVersion"] = runtimeVersion;
            }
        }
    }

    public static void ValidateIdentityClosure(ReleaseLockDocument candidate, CatalogDocument catalog)
    {
        RequireEqual(candidate.ReleaseId, catalog.ReleaseId, "catalog.releaseId");
        foreach (var toolchain in catalog.Toolchains.Where(static item => item.Availability.IsSelectable))
        {
            var component = RequireCatalogComponent(candidate, toolchain.Id, "toolchain", toolchain.ResolvedVersion);
            if (toolchain.IdentitySourceComponentId is { } sourceId)
                RequireDerivedIdentity(candidate, sourceId, toolchain.Id, component);
        }
        foreach (var processor in catalog.ArtifactProcessors.Where(static item => item.Availability.IsSelectable))
            RequireCatalogComponent(candidate, processor.Id, "artifact-processor", processor.ResolvedVersion);
        foreach (var runtime in catalog.Runtimes.Where(static item => item.Availability.IsSelectable))
            RequireCatalogComponent(candidate, runtime.Id, "runtime", runtime.ResolvedVersion);
        ValidateRuntimeIdentityClosure(candidate, catalog);
        _ = ReferenceSetIdentityResolver.ResolveExpectedDigests(catalog, candidate);
    }

    public static CandidateValidationEndpoints CreateValidationEndpoints(string candidateDigest, CatalogDocument catalog, string deploymentImagesPath)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(deploymentImagesPath);
        var offset = Convert.ToInt32(DigestHex(candidateDigest)[..3], 16) % 500 * 20;
        var basePort = 20000 + offset;
        var serviceNames = LoadValidationServiceNames(catalog, deploymentImagesPath);
        var ports = serviceNames.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select((service, index) => (service, port: basePort + index + 1)).ToDictionary(static value => value.service, static value => value.port, StringComparer.Ordinal);
        var endpoints = serviceNames.ToDictionary(static pair => pair.Key, pair => $"http://127.0.0.1:{ports[pair.Value]}", StringComparer.Ordinal);
        return new CandidateValidationEndpoints
        {
            Gateway = $"http://127.0.0.1:{basePort}",
            Services = endpoints,
            ServiceNames = serviceNames
        };
    }

    public static string CreateValidationCompose(CandidateValidationEndpoints endpoints, string candidateDigest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateDigest);
        var services = endpoints.ServiceNames.GroupBy(static pair => pair.Value, StringComparer.Ordinal).ToDictionary(static group => group.Key, group => endpoints.Services[group.First().Key], StringComparer.Ordinal);
        var builder = new StringBuilder("# Generated for candidate identity validation only.\nservices:\n");
        foreach (var service in services)
        {
            var port = new Uri(service.Value).Port;
            builder.Append("  ").Append(service.Key).Append(":\n").Append("    ports:\n").Append("      - \"127.0.0.1:").Append(port).Append(":8080\"\n");
            if (service.Key == "runtime-supervisor")
            {
                builder.Append("    environment:\n").Append("      RuntimeSupervisor__ResourceScope: \"").Append(candidateDigest).Append("\"\n");
            }
        }
        return builder.ToString();
    }

    private static Dictionary<string, string> LoadValidationServiceNames(CatalogDocument catalog, string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var images = document.RootElement.GetProperty("images").EnumerateArray().ToArray();
        var byToolchain = catalog.Toolchains.ToDictionary(static item => item.Id, StringComparer.Ordinal);
        var serviceNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var image in images)
        {
            if (!image.TryGetProperty("composeService", out var serviceElement) || serviceElement.ValueKind != JsonValueKind.String)
                continue;
            var service = serviceElement.GetString();
            if (string.IsNullOrWhiteSpace(service))
                continue;
            if (image.TryGetProperty("toolchainId", out var toolchainElement) && toolchainElement.ValueKind == JsonValueKind.String)
            {
                var toolchainId = toolchainElement.GetString()!;
                if (!byToolchain.TryGetValue(toolchainId, out var toolchain))
                    continue;
                foreach (var profile in catalog.Toolchains.Where(profile => profile.Availability.IsSelectable && string.Equals(profile.WorkerId, toolchain.WorkerId, StringComparison.Ordinal)))
                    AddService(serviceNames, profile.Id, service);
            }
            if (image.TryGetProperty("artifactProcessorId", out var processorElement) && processorElement.ValueKind == JsonValueKind.String)
            {
                var processorId = processorElement.GetString()!;
                if (catalog.ArtifactProcessors.Any(processor => processor.Availability.IsSelectable && string.Equals(processor.Id, processorId, StringComparison.Ordinal)))
                    AddService(serviceNames, processorId, service);
            }
            if (string.Equals(service, "runtime-supervisor", StringComparison.Ordinal))
                AddService(serviceNames, "runtime-supervisor", service);
        }

        foreach (var toolchain in catalog.Toolchains.Where(static item => item.Availability.IsSelectable))
            RequireService(serviceNames, toolchain.Id, "toolchain");
        foreach (var processor in catalog.ArtifactProcessors.Where(static item => item.Availability.IsSelectable))
            RequireService(serviceNames, processor.Id, "artifact processor");
        RequireService(serviceNames, "runtime-supervisor", "Runtime Supervisor");
        return serviceNames;
    }

    private static void AddService(Dictionary<string, string> services, string id, string service)
    {
        if (services.TryGetValue(id, out var previous) && !string.Equals(previous, service, StringComparison.Ordinal))
            throw new ProfileUpdateValidationException($"Validation component '{id}' maps to both services '{previous}' and '{service}'.");
        services[id] = service;
    }

    private static void RequireService(Dictionary<string, string> services, string id, string kind)
    {
        if (!services.ContainsKey(id))
            throw new ProfileUpdateValidationException($"Selectable {kind} '{id}' has no Compose service in deploy/images.json.");
    }

    private static LockedComponent RequireCatalogComponent(ReleaseLockDocument candidate, string id, string kind, string expectedVersion)
    {
        if (!candidate.Components.TryGetValue(id, out var component))
            throw new ProfileUpdateValidationException($"Catalog {kind} '{id}' has no corresponding lock component.");
        if (!string.Equals(component.Kind, kind, StringComparison.Ordinal))
        {
            throw new ProfileUpdateValidationException($"Candidate lock component '{id}' must have kind '{kind}', actual '{component.Kind}'.");
        }
        RequireEqual(component.ResolvedVersion, expectedVersion, $"catalog component '{id}' resolvedVersion");
        return component;
    }

    private static void RequireDerivedIdentity(ReleaseLockDocument candidate, string sourceId, string derivedId, LockedComponent derived)
    {
        var source = Component(candidate, sourceId);
        var expected = source with { Kind = derived.Kind, ResolvedVersion = derived.ResolvedVersion, PatchDigest = null, ImageId = null };
        if (derived != expected)
        {
            throw new ProfileUpdateValidationException($"Candidate derived component '{derivedId}' must copy the complete input identity of '{sourceId}'.");
        }
    }

    /// <summary>
    /// Verifies that every runtime which could be selected by a candidate has
    /// a closed identity between the catalog, the release lock, and the
    /// eventual runtime image. Matrix-generated profiles deliberately use a
    /// <c>payload-sha512:</c> marker while they are blocked; that marker is a
    /// payload provenance hint, not a Git commit and must never cross the
    /// promotion boundary as <c>RuntimeCommit</c> or <c>JitCommit</c>.
    /// </summary>
    private static void ValidateRuntimeIdentityClosure(ReleaseLockDocument candidate, CatalogDocument catalog)
    {
        foreach (var runtime in catalog.Runtimes.Where(static runtime => runtime.Availability.IsSelectable))
        {
            if (!candidate.Components.TryGetValue(runtime.Id, out var component))
            {
                throw new ProfileUpdateValidationException($"Selectable runtime '{runtime.Id}' has no corresponding lock component; " + "a matrix payload must be materialized into the release lock before promotion.");
            }

            if (!string.Equals(component.Kind, "runtime", StringComparison.Ordinal))
            {
                throw new ProfileUpdateValidationException($"Selectable runtime '{runtime.Id}' is backed by lock component kind '{component.Kind}', " + "not 'runtime'.");
            }

            if (!RequiresCommitIdentity(runtime))
            {
                // Framework/Wine and Mono runtimes are operator payloads. Their
                // identity is the immutable image/archive digest, never a
                // CoreCLR Git commit (and never a payload-sha512 marker).
                if (!IsAbsentOrNotApplicable(runtime.RuntimeCommit) || !IsAbsentOrNotApplicable(runtime.JitVersion) || !IsAbsentOrNotApplicable(runtime.JitCommit))
                {
                    throw new ProfileUpdateValidationException($"Selectable operator runtime '{runtime.Id}' may only declare the canonical " + "'not-applicable' RuntimeCommit/JitVersion/JitCommit identity.");
                }

                if (!IsSha256(component.Digest))
                {
                    throw new ProfileUpdateValidationException($"Selectable operator runtime '{runtime.Id}' must have an immutable sha256 lock digest; " + "a payload-sha512 marker is not an operator image identity.");
                }

                continue;
            }

            var expectedRuntimeCommit = RequiredCommit(component, $"{runtime.Id}.commit");
            var expectedJitCommit = RequiredJitCommit(component, $"{runtime.Id}.jitCommit");
            RequireCommitIdentity(expectedRuntimeCommit, $"{runtime.Id}.commit");
            RequireCommitIdentity(expectedJitCommit, $"{runtime.Id}.jitCommit");
            RequireCommitIdentity(runtime.RuntimeCommit, $"catalog.runtimes[{runtime.Id}].runtimeCommit");
            RequireCommitIdentity(runtime.JitCommit, $"catalog.runtimes[{runtime.Id}].jitCommit");
            RequireEqual(expectedRuntimeCommit, runtime.RuntimeCommit!, $"catalog.runtimes[{runtime.Id}].runtimeCommit", ignoreCase: true);
            RequireEqual(expectedJitCommit, runtime.JitCommit!, $"catalog.runtimes[{runtime.Id}].jitCommit", ignoreCase: true);
        }
    }

    private static bool RequiresCommitIdentity(RuntimeManifest runtime) =>
        !string.Equals(runtime.Family, "netfx-clr-wine", StringComparison.Ordinal) &&
        !string.Equals(runtime.Family, "mono", StringComparison.Ordinal);

    private static bool IsAbsentOrNotApplicable(string? value) => value is null || string.Equals(value, "not-applicable", StringComparison.Ordinal);

    private static void RequireCommitIdentity(string? value, string field)
    {
        if (!IsCommit(value))
        {
            throw new ProfileUpdateValidationException($"Runtime identity '{field}' must be a 40- or 64-character hexadecimal commit; " + "payload-sha512 markers must be materialized into the lock before promotion.");
        }
    }

    private static bool IsCommit(string? value) =>
        value is { Length: 40 or 64 } &&
        value.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsSha256(string? value) =>
        value is { Length: 71 } &&
        value.StartsWith("sha256:", StringComparison.Ordinal) &&
        value[7..].All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static void RequireProcessor(ReleaseLockDocument candidate, CatalogDocument catalog, string componentId, string catalogId) => RequireEqual(Version(candidate, componentId), catalog.ArtifactProcessors.Single(item => item.Id == catalogId).ResolvedVersion, $"catalog.artifactProcessors[{catalogId}].resolvedVersion");

    private static void RequireEqual(string expected, string actual, string field, bool ignoreCase = false)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(expected, actual, comparison))
            throw new ProfileUpdateValidationException($"Candidate identity mismatch for {field}: expected '{expected}', actual '{actual}'.");
    }

    private static LockedComponent Component(ReleaseLockDocument candidate, string id) =>
        candidate.Components.TryGetValue(id, out var component)
            ? component : throw new ProfileUpdateValidationException($"Candidate lock is missing component '{id}'.");

    private static string Version(ReleaseLockDocument candidate, string id) => Component(candidate, id).ResolvedVersion;

    private static string RequiredCommit(LockedComponent component, string id) =>
        Required(component.Commit, $"{id}.commit");

    private static string RequiredJitCommit(LockedComponent component, string id) =>
        Required(component.JitCommit, $"{id}.jitCommit");

    private static string ConstGenericsVerificationRevision(ReleaseLockDocument candidate, LockedComponent ilSpySource, LockedComponent runtimeSource)
    {
        var ilSpyCommit = RequiredCommit(ilSpySource, "const-generics-ilspy-source");
        var runtimeCommit = RequiredCommit(runtimeSource, "const-generics-runtime-source");
        var componentVersion = Version(candidate, "artifacts-const-generics");
        var prefix = $"{ilSpyCommit[..12]}-{runtimeCommit[..12]}-";
        if (!componentVersion.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ProfileUpdateValidationException("Candidate lock component 'artifacts-const-generics' does not match its ILSpy and runtime source commits.");
        }
        var revision = componentVersion[prefix.Length..];
        if (revision.Length == 0 || !(char.IsAsciiLetterLower(revision[0]) || char.IsAsciiDigit(revision[0])) || revision.Any(static character => !(char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character is '.' or '-')))
        {
            throw new ProfileUpdateValidationException("Candidate lock component 'artifacts-const-generics' has an invalid processor revision.");
        }
        return revision;
    }

    private static string PackageDigest(LockedComponent component, string id) =>
        !string.IsNullOrWhiteSpace(component.PackageContentHash)
            ? component.PackageContentHash : !string.IsNullOrWhiteSpace(component.Sha512)
                ? $"sha512:{component.Sha512}" : throw new ProfileUpdateValidationException($"Candidate lock component '{id}' has no package digest.");

    private static string Required(string? value, string field) =>
        !string.IsNullOrWhiteSpace(value)
            ? value : throw new ProfileUpdateValidationException($"Candidate lock field '{field}' is required.");

    private static string RequiredJsonString(JsonObject document, string property, string profileId) =>
        document[property] is JsonValue value &&
        value.TryGetValue<string>(out var text) &&
        !string.IsNullOrWhiteSpace(text)
            ? text : throw new ProfileUpdateValidationException($"Runtime profile '{profileId}' field '{property}' is required.");

    private static string RetagImage(string image, string releaseId)
    {
        var tag = Required(releaseId, "releaseId");
        if (image.Contains('@', StringComparison.Ordinal))
        {
            throw new ProfileUpdateValidationException("ConstGenerics source runtime profile must use a repository tag, not a digest.");
        }
        var lastSlash = image.LastIndexOf('/');
        var lastColon = image.LastIndexOf(':');
        var repository = lastColon > lastSlash ? image[..lastColon] : image;
        return $"{repository}:{tag}";
    }

    private static string DigestHex(string digest)
    {
        if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || digest.Length != 71)
        {
            throw new ProfileUpdateValidationException($"'{digest}' is not a SHA-256 digest.");
        }
        foreach (var character in digest.AsSpan(7))
        {
            if (!char.IsAsciiHexDigit(character) || char.IsAsciiLetterUpper(character))
                throw new ProfileUpdateValidationException($"'{digest}' is not a SHA-256 digest.");
        }
        return digest[7..];
    }

    private static byte[] Serialize<T>(T value) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions) + "\n");
}

public sealed record CandidateValidationEndpoints
{
    public required string Gateway { get; init; }
    public required IReadOnlyDictionary<string, string> Services { get; init; }
    public IReadOnlyDictionary<string, string> ServiceNames { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
