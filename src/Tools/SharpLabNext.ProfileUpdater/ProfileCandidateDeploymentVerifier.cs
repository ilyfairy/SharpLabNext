using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SharpLabNext.Catalog;
using SharpLabNext.Contracts;

namespace SharpLabNext.ProfileUpdater;

public sealed record ProfileCandidateVerificationOptions
{
    public required string LockPath { get; init; }
    public required string CatalogPath { get; init; }
    public required string DeploymentImagesPath { get; init; }
    public required string EndpointsPath { get; init; }
    public required string BundlePath { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
}

public sealed record ProfileCandidateVerificationResult(string ReleaseId, string CatalogRevision, int WorkersVerified, int RuntimesVerified);

public sealed class ProfileCandidateDeploymentVerifier(HttpClient httpClient)
{
    // Candidate endpoint/configuration files are versioned canonical files
    // and retain their existing lower-camel shape. Responses fetched from a
    // SharpLabNext service use the strict PascalCase business contract.
    private static readonly JsonSerializerOptions CanonicalJsonOptions =
        ContractJson.CreateCanonicalSerializerOptions();
    private static readonly JsonSerializerOptions WireJsonOptions =
        ContractJson.CreateSerializerOptions();

    public async Task<ProfileCandidateVerificationResult> VerifyAsync(ProfileCandidateVerificationOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "The verification timeout must be positive.");

        var releaseLock = await CatalogLoader.LoadReleaseLockAsync(options.LockPath, cancellationToken);
        var candidateCatalog = await CatalogLoader.LoadCatalogAsync(options.CatalogPath, cancellationToken);
        CandidateReleaseMaterializer.ValidateIdentityClosure(releaseLock, candidateCatalog);
        var expectedReferenceSetDigests = ReferenceSetIdentityResolver.ResolveExpectedDigests(candidateCatalog, releaseLock);
        var deployment = await ReadDeploymentAsync(options.DeploymentImagesPath, cancellationToken);
        var endpoints = await ReadJsonAsync<CandidateValidationEndpoints>(options.EndpointsPath, cancellationToken);
        var bundle = await ReadJsonAsync<CandidateBundle>(options.BundlePath, cancellationToken);
        RequireEqual(releaseLock.ReleaseId, bundle.ReleaseId, "bundle.releaseId");

        var images = IndexBundleImages(bundle.Images);
        var bindings = CreateBindings(candidateCatalog, deployment, endpoints, images, releaseLock);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.Timeout);

        await VerifyGatewayAsync(endpoints.Gateway, releaseLock, candidateCatalog, timeout.Token);

        var workersVerified = 0;
        var verifiedReferenceSetContents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var worker in bindings.Workers)
        {
            workersVerified += await VerifyWorkerAsync(endpoints, worker, releaseLock, candidateCatalog, expectedReferenceSetDigests, verifiedReferenceSetContents, timeout.Token);
        }

        var runtimesVerified = await VerifyRuntimesAsync(endpoints, releaseLock, candidateCatalog, bindings.Runtimes, bindings.SupervisorImage, timeout.Token);
        return new ProfileCandidateVerificationResult(releaseLock.ReleaseId, candidateCatalog.Revision, workersVerified, runtimesVerified);
    }

    private async Task VerifyGatewayAsync(string gatewayEndpoint, ReleaseLockDocument releaseLock, CatalogDocument candidateCatalog, CancellationToken cancellationToken)
    {
        using var system = await GetJsonAsync(Endpoint(gatewayEndpoint, "/api/v1/system"), cancellationToken);
        RequireEqual("gateway", RequiredString(system.RootElement, "Id"), "gateway.system.Id");
        RequireEqual(releaseLock.ReleaseId, RequiredString(system.RootElement, "ReleaseId"), "gateway.system.ReleaseId");

        var remoteCatalog = await GetAsync<CatalogDocument>(Endpoint(gatewayEndpoint, "/api/v1/catalog"), cancellationToken);
        RequireEqual(candidateCatalog.Revision, remoteCatalog.Revision, "gateway.catalog.revision");
        CandidateReleaseMaterializer.ValidateIdentityClosure(releaseLock, remoteCatalog);
    }

    private async Task<int> VerifyWorkerAsync(CandidateValidationEndpoints endpoints, WorkerBinding binding, ReleaseLockDocument releaseLock, CatalogDocument catalog, IReadOnlyDictionary<string, string> expectedReferenceSetDigests, IDictionary<string, string> verifiedReferenceSetContents, CancellationToken cancellationToken)
    {
        var endpointProfileId = binding.EndpointProfileId;
        if (!endpoints.Services.TryGetValue(endpointProfileId, out var endpoint))
            throw Failure($"Candidate endpoints do not contain service '{endpointProfileId}'.");

        var descriptor = await GetAsync<WorkerDescriptor>(Endpoint(endpoint, "/api/v1/worker/describe"), cancellationToken);
        if (!binding.ProfileIds.Contains(descriptor.Service.Id, StringComparer.Ordinal))
            throw Failure($"Candidate identity mismatch for worker[{endpointProfileId}].service.id: '{descriptor.Service.Id}' is not one of the bound profiles.");
        RequireEqual(releaseLock.ReleaseId, descriptor.Service.ReleaseId, $"worker[{endpointProfileId}].service.releaseId");
        RequireEqual("ready", descriptor.Service.Status, $"worker[{endpointProfileId}].service.status");
        if (descriptor.WorkerKind != binding.Kind)
            throw Failure($"Candidate identity mismatch for worker[{endpointProfileId}].workerKind: expected '{binding.Kind}', actual '{descriptor.WorkerKind}'.");
        RequireEqual(binding.Image.ImageId, descriptor.WorkerImageId, $"worker[{endpointProfileId}].workerImageId");
        if (!descriptor.ProfileIds.Contains(endpointProfileId, StringComparer.Ordinal))
            throw Failure($"Worker '{endpointProfileId}' does not advertise its candidate profile ID.");
        var missingProfiles = binding.ProfileIds.Where(profileId => !descriptor.ProfileIds.Contains(profileId, StringComparer.Ordinal)).ToArray();
        if (missingProfiles.Length > 0)
            throw Failure($"Worker '{endpointProfileId}' does not advertise candidate profiles: {string.Join(", ", missingProfiles)}.");
        ValidateWorkerIdentity(endpointProfileId, descriptor.Identity, binding.Components);

        if (binding.Kind == WorkerKind.Toolchain)
        {
            foreach (var profileId in binding.ProfileIds)
                ValidateReferenceSetAttestations(profileId, descriptor.ReferenceSets, releaseLock, catalog, expectedReferenceSetDigests, verifiedReferenceSetContents);
        }

        return 1;
    }

    private static void ValidateWorkerIdentity(string workerId, IReadOnlyDictionary<string, string>? identity, IReadOnlyList<LockedComponent> components)
    {
        if (identity is null)
            return;
        var versions = components.Select(static component => component.ResolvedVersion).Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();
        var commits = components.SelectMany(static component => new[] { component.Commit, component.JitCommit }).OfType<string>().Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();
        foreach (var pair in identity)
        {
            var expected = pair.Key.Contains("commit", StringComparison.OrdinalIgnoreCase) ? commits : pair.Key.Contains("version", StringComparison.OrdinalIgnoreCase) ? versions : [];
            if (expected.Length == 0)
                continue;
            var matches = expected.Any(value => string.Equals(value, pair.Value, StringComparison.OrdinalIgnoreCase) || pair.Key.Contains("version", StringComparison.OrdinalIgnoreCase) && value.StartsWith(pair.Value + "-", StringComparison.Ordinal));
            if (!matches)
                throw Failure($"Candidate identity mismatch for worker[{workerId}].identity.{pair.Key}: actual '{pair.Value}' is not present in the release lock.");
        }
    }

    private static async Task<IReadOnlyList<DeploymentImageBinding>> ReadDeploymentAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, cancellationToken));
            if (!document.RootElement.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
                throw Failure("Deployment image manifest must contain an images array.");

            var result = new List<DeploymentImageBinding>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var image in images.EnumerateArray())
            {
                if (image.ValueKind != JsonValueKind.Object)
                    throw Failure("Deployment image manifest contains a non-object image entry.");
                var id = RequiredJsonString(image, "id", "deployment image");
                if (!ids.Add(id))
                    throw Failure($"Deployment image '{id}' is duplicated.");
                var selectors = new[]
                {
                    OptionalJsonString(image, "toolchainId", id),
                    OptionalJsonString(image, "artifactProcessorId", id),
                    OptionalJsonString(image, "runtimeId", id)
                }.Where(static value => value is not null).Cast<string>().ToArray();
                if (selectors.Length > 1)
                    throw Failure($"Deployment image '{id}' has conflicting component selectors.");

                var lockIds = new List<string>();
                AddLockId(lockIds, OptionalJsonString(image, "lockComponentId", id));
                if (image.TryGetProperty("lockComponentIds", out var lockArray))
                {
                    if (lockArray.ValueKind != JsonValueKind.Array)
                        throw Failure($"Deployment image '{id}' lockComponentIds must be an array.");
                    foreach (var lockId in lockArray.EnumerateArray())
                        AddLockId(lockIds, RequiredJsonString(lockId, id, "lockComponentIds"));
                }

                result.Add(new DeploymentImageBinding(id, OptionalJsonString(image, "composeService", id), OptionalJsonString(image, "toolchainId", id), OptionalJsonString(image, "artifactProcessorId", id), OptionalJsonString(image, "runtimeId", id), lockIds));
            }
            return result;
        }
        catch (ProfileUpdateValidationException)
        {
            throw;
        }
        catch (JsonException exception)
        {
            throw Failure($"Deployment image manifest '{path}' is invalid JSON: {exception.Message}");
        }
        catch (IOException exception)
        {
            throw Failure($"Deployment image manifest '{path}' could not be read: {exception.Message}");
        }
    }

    private static CandidateBindings CreateBindings(CatalogDocument catalog, IReadOnlyList<DeploymentImageBinding> definitions, CandidateValidationEndpoints endpoints, IReadOnlyDictionary<string, CandidateBundleImage> images, ReleaseLockDocument releaseLock)
    {
        var knownSelectors = catalog.Toolchains.Select(static item => item.Id).Concat(catalog.ArtifactProcessors.Select(static item => item.Id)).Concat(catalog.Runtimes.Select(static item => item.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var definition in definitions.Where(static definition => definition.SelectorId is not null))
            if (!knownSelectors.Contains(definition.SelectorId!))
                throw Failure($"Deployment image '{definition.Id}' references unknown catalog component '{definition.SelectorId}'.");

        var plans = catalog.Toolchains.Where(static item => item.Availability.IsSelectable).Select(static item => new WorkerPlan(item.WorkerId, item.Id, WorkerKind.Toolchain))
            .Concat(catalog.ArtifactProcessors.Where(static item => item.Availability.IsSelectable).Select(static item => new WorkerPlan(item.WorkerId, item.Id, WorkerKind.ArtifactProcessor)))
            .GroupBy(static item => item.WorkerId, StringComparer.Ordinal);
        var workers = new List<WorkerBinding>();
        foreach (var group in plans)
        {
            var entries = group.ToArray();
            if (entries.Select(static item => item.Kind).Distinct().Count() != 1)
                throw Failure($"Worker '{group.Key}' is used by both toolchain and artifact-processor profiles.");
            var profileIds = entries.Select(static item => item.ProfileId).OrderBy(static id => id, StringComparer.Ordinal).ToArray();
            var matches = definitions.Where(definition => profileIds.Contains(definition.SelectorId, StringComparer.Ordinal)).ToArray();
            if (matches.Length != 1)
                throw Failure($"Worker '{group.Key}' must have exactly one deployment image for profiles: {string.Join(", ", profileIds)}.");
            var definition = matches[0];
            if (definition.ToolchainId is null && definition.ArtifactProcessorId is null)
                throw Failure($"Worker deployment image '{definition.Id}' has no worker selector.");
            var selector = Component(releaseLock, definition.SelectorId!);
            var expectedKind = entries[0].Kind == WorkerKind.Toolchain ? "toolchain" : "artifact-processor";
            if (!string.Equals(selector.Kind, expectedKind, StringComparison.Ordinal))
                throw Failure($"Deployment image '{definition.Id}' selector '{definition.SelectorId}' has lock kind '{selector.Kind}', expected '{expectedKind}'.");
            var image = RequireBundleImage(images, definition.Id);
            var components = ResolveLockComponents(definition, releaseLock);
            ValidateWorkerEndpoints(profileIds, definition, endpoints);
            workers.Add(new WorkerBinding(group.Key, entries[0].Kind, profileIds[0], profileIds, definition, image, components));
        }

        var runtimes = new Dictionary<string, RuntimeBinding>(StringComparer.Ordinal);
        foreach (var runtime in catalog.Runtimes.Where(static item => item.Availability.IsSelectable))
        {
            var matches = definitions.Where(definition => string.Equals(definition.RuntimeId, runtime.Id, StringComparison.Ordinal)).ToArray();
            if (matches.Length != 1)
                throw Failure($"Runtime '{runtime.Id}' must have exactly one deployment image definition.");
            var definition = matches[0];
            var primary = Component(releaseLock, runtime.Id);
            if (!string.Equals(primary.Kind, "runtime", StringComparison.Ordinal))
                throw Failure($"Runtime '{runtime.Id}' has lock kind '{primary.Kind}', expected 'runtime'.");
            runtimes.Add(runtime.Id, new RuntimeBinding(definition, RequireBundleImage(images, definition.Id), primary, ResolveLockComponents(definition, releaseLock)));
        }

        var supervisorDefinition = definitions.SingleOrDefault(static definition => string.Equals(definition.Id, "runtime-supervisor", StringComparison.Ordinal));
        if (supervisorDefinition is null)
            throw Failure("Deployment image manifest does not contain the Runtime Supervisor image.");
        if (supervisorDefinition.SelectorId is not null)
            throw Failure("Runtime Supervisor deployment image must not select a catalog component.");
        return new CandidateBindings(workers, runtimes, RequireBundleImage(images, supervisorDefinition.Id));
    }

    private static void ValidateWorkerEndpoints(IReadOnlyList<string> profileIds, DeploymentImageBinding definition, CandidateValidationEndpoints endpoints)
    {
        if (string.IsNullOrWhiteSpace(definition.ComposeService))
            throw Failure($"Worker deployment image '{definition.Id}' has no Compose service.");
        string? expectedEndpoint = null;
        foreach (var profileId in profileIds)
        {
            if (!endpoints.ServiceNames.TryGetValue(profileId, out var serviceName) || !string.Equals(serviceName, definition.ComposeService, StringComparison.Ordinal))
                throw Failure($"Candidate endpoint mapping for '{profileId}' does not match Compose service '{definition.ComposeService}'.");
            if (!endpoints.Services.TryGetValue(profileId, out var endpoint))
                throw Failure($"Candidate endpoints do not contain a service for worker profile '{profileId}'.");
            if (expectedEndpoint is not null && !string.Equals(expectedEndpoint, endpoint, StringComparison.Ordinal))
                throw Failure($"Worker profiles '{string.Join(", ", profileIds)}' do not share one endpoint.");
            expectedEndpoint = endpoint;
        }
    }

    private static CandidateBundleImage RequireBundleImage(IReadOnlyDictionary<string, CandidateBundleImage> images, string id)
    {
        if (!images.TryGetValue(id, out var image))
            throw Failure($"Candidate bundle does not contain deployment image '{id}'.");
        if (!IsSha256(image.ImageId))
            throw Failure($"Candidate bundle image '{id}' does not have an immutable image ID.");
        return image;
    }

    private static List<LockedComponent> ResolveLockComponents(DeploymentImageBinding definition, ReleaseLockDocument releaseLock)
    {
        var ids = definition.LockComponentIds.ToList();
        if (definition.SelectorId is { } selectorId && !ids.Contains(selectorId, StringComparer.Ordinal))
            ids.Add(selectorId);
        var components = new List<LockedComponent>(ids.Count);
        foreach (var id in ids)
        {
            if (!releaseLock.Components.TryGetValue(id, out var component))
                throw Failure($"Deployment image '{definition.Id}' references missing lock component '{id}'.");
            components.Add(component);
        }
        return components;
    }

    private static Dictionary<string, CandidateBundleImage> IndexBundleImages(IReadOnlyList<CandidateBundleImage> images)
    {
        var result = new Dictionary<string, CandidateBundleImage>(StringComparer.Ordinal);
        foreach (var image in images)
        {
            if (string.IsNullOrWhiteSpace(image.Id) || !result.TryAdd(image.Id, image))
                throw Failure($"Candidate bundle contains duplicate or empty image ID '{image.Id}'.");
        }
        return result;
    }

    private static void AddLockId(List<string> ids, string? id)
    {
        if (id is null)
            return;
        if (ids.Contains(id, StringComparer.Ordinal))
            throw Failure($"Deployment image lock component '{id}' is duplicated.");
        ids.Add(id);
    }

    private static string RequiredJsonString(JsonElement element, string propertyName, string context)
    {
        if (element.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(element.GetString()))
            return element.GetString()!;
        if (element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            return value.GetString()!;
        throw Failure($"{context} field '{propertyName}' must be a non-empty string.");
    }

    private static string? OptionalJsonString(JsonElement element, string propertyName, string context)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
            return value.GetString();
        throw Failure($"{context} field '{propertyName}' must be a string.");
    }



    private static void ValidateReferenceSetAttestations(string profileId, IReadOnlyList<ReferenceSetAttestation>? referenceSets, ReleaseLockDocument releaseLock, CatalogDocument catalog, IReadOnlyDictionary<string, string> expectedReferenceSetDigests, IDictionary<string, string> verifiedReferenceSetContents)
    {
        var toolchain = catalog.Toolchains.SingleOrDefault(item => string.Equals(item.Id, profileId, StringComparison.Ordinal));
        if (toolchain is null)
            throw Failure($"Candidate catalog does not contain toolchain '{profileId}'.");
        if (referenceSets is null)
            throw Failure($"Worker '{profileId}' omitted reference-set attestations.");

        var attestations = new Dictionary<string, ReferenceSetAttestation>(StringComparer.Ordinal);
        foreach (var attestation in referenceSets)
        {
            if (string.IsNullOrWhiteSpace(attestation.Id) || !attestations.TryAdd(attestation.Id, attestation) || !IsSha256(attestation.ContentDigest) || string.IsNullOrWhiteSpace(attestation.Provenance?.Kind) || string.IsNullOrWhiteSpace(attestation.Provenance.ResolvedVersion))
            {
                throw Failure($"Worker '{profileId}' reported an invalid reference-set attestation.");
            }
        }

        foreach (var referenceSetId in toolchain.AllowedReferenceSetIds)
        {
            if (!attestations.TryGetValue(referenceSetId, out var attestation))
                throw Failure($"Worker '{profileId}' omitted reference set '{referenceSetId}'.");
            var manifest = catalog.ReferenceSets.Single(item => string.Equals(item.Id, referenceSetId, StringComparison.Ordinal));
            var component = Component(releaseLock, referenceSetId);
            var expectedDigest = expectedReferenceSetDigests.TryGetValue(referenceSetId, out var selectableDigest)
                ? selectableDigest : ReferenceSetIdentityResolver.ResolveLockedDigest(component, referenceSetId);
            var isOperatorImage = component.SourceUri?.StartsWith("docker://", StringComparison.Ordinal) == true;
            RequireEqual(expectedDigest, attestation.Digest, $"worker[{profileId}].referenceSets[{referenceSetId}].digest");
            if (verifiedReferenceSetContents.TryGetValue(referenceSetId, out var verifiedContentDigest))
            {
                RequireEqual(verifiedContentDigest, attestation.ContentDigest, $"worker[{profileId}].referenceSets[{referenceSetId}].contentDigest");
            }
            else if (isOperatorImage)
            {
                RequireEqual("operator-image", attestation.Provenance.Kind, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.kind");
                RequireEqual(Required(component.SourceUri, $"{referenceSetId}.sourceUri"), attestation.Provenance.SourceUri ?? string.Empty, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.sourceUri");
                RequireEqual(expectedDigest, attestation.Provenance.SourceArchiveDigest ?? string.Empty, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.sourceArchiveDigest");
            }
            else
            {
                verifiedReferenceSetContents.Add(referenceSetId, attestation.ContentDigest);
            }
            RequireEqual(manifest.TargetFramework, attestation.TargetFramework, $"worker[{profileId}].referenceSets[{referenceSetId}].targetFramework");
            RequireEqual(component.ResolvedVersion, attestation.Provenance.ResolvedVersion, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.resolvedVersion");

            if (!string.IsNullOrWhiteSpace(component.Package))
            {
                RequireEqual("nuget-package", attestation.Provenance.Kind, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.kind");
                RequireEqual(component.Package, attestation.Provenance.Package ?? string.Empty, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.package");
                RequireEqual(Required(component.SourceUri, $"{referenceSetId}.sourceUri"), attestation.Provenance.SourceUri ?? string.Empty, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.sourceUri");
                RequireEqual(
                    $"sha512:{Required(component.Sha512, $"{referenceSetId}.sha512")}",
                    attestation.Provenance.SourceArchiveDigest ?? string.Empty,
                    $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.sourceArchiveDigest");
            }
            else if (string.Equals(attestation.Provenance.Kind, "nuget-package-composition", StringComparison.Ordinal))
            {
                ValidateCompositeReferenceSet(referenceSetId, component, attestation);
            }
            else if (!isOperatorImage)
            {
                RequireEqual("source-build", attestation.Provenance.Kind, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.kind");
                RequireEqual(Required(component.Commit, $"{referenceSetId}.commit"), attestation.Provenance.Commit ?? string.Empty, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.commit", ignoreCase: true);
                RequireEqual(Required(component.SourceUri, $"{referenceSetId}.sourceUri"), attestation.Provenance.SourceUri ?? string.Empty, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.sourceUri");
                RequireEqual(expectedDigest, attestation.Provenance.SourceArchiveDigest ?? string.Empty, $"worker[{profileId}].referenceSets[{referenceSetId}].provenance.sourceArchiveDigest");
            }
        }
    }

    private static void ValidateCompositeReferenceSet(string referenceSetId, LockedComponent component, ReferenceSetAttestation attestation)
    {
        if (!string.Equals(referenceSetId, "netfx30-managed-ref", StringComparison.Ordinal) ||
            !string.Equals(attestation.TargetFramework, "net30", StringComparison.Ordinal) ||
            !string.Equals(component.ResolvedVersion, "net30-union-v1", StringComparison.Ordinal) ||
            !string.Equals(attestation.Provenance.ResolvedVersion, "net30-union-v1", StringComparison.Ordinal) ||
            component.Digest is null ||
            !IsSha256(component.Digest) ||
            attestation.Provenance.Package is not null ||
            attestation.Provenance.SourceUri is not null ||
            attestation.Provenance.Commit is not null ||
            attestation.Provenance.SourceArchiveDigest is not null)
        {
            throw Failure($"Reference set '{referenceSetId}' has invalid composite release identity.");
        }

        var sources = attestation.Provenance.Sources;
        if (sources is null || sources.Count != 2 || !ValidCompositeSource(sources[0], "base", "all") || !ValidCompositeSource(sources[1], "extension", "assembly-version:3.0.0.0"))
        {
            throw Failure($"Reference set '{referenceSetId}' has invalid composite source provenance.");
        }

        var canonical = new StringBuilder().Append("referenceSet=").Append(referenceSetId).Append('\n').Append("targetFramework=").Append(attestation.TargetFramework).Append('\n').Append("kind=").Append(attestation.Provenance.Kind).Append('\n').Append("resolvedVersion=").Append(attestation.Provenance.ResolvedVersion).Append('\n');
        foreach (var source in sources)
        {
            canonical.Append("source=").Append(source.Role).Append('\t').Append(source.Selection).Append('\t').Append(source.Package).Append('\t').Append(source.ResolvedVersion).Append('\t').Append(source.SourceUri).Append('\t').Append(source.SourceArchiveDigest).Append('\t').Append(source.PackageContentHash).Append('\n');
        }
        var actualDigest = $"sha256:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))).ToLowerInvariant()}";
        RequireEqual(component.Digest, actualDigest, $"referenceSets[{referenceSetId}].compositeSourceIdentity");
    }

    private static bool ValidCompositeSource(ReferenceSetProvenanceSource source, string role, string selection) =>
        string.Equals(source.Role, role, StringComparison.Ordinal) &&
        string.Equals(source.Selection, selection, StringComparison.Ordinal) &&
        IsCanonicalValue(source.Package) &&
        IsCanonicalValue(source.ResolvedVersion) &&
        IsCanonicalValue(source.SourceUri) &&
        IsCanonicalValue(source.SourceArchiveDigest) &&
        IsCanonicalValue(source.PackageContentHash) &&
        Uri.TryCreate(source.SourceUri, UriKind.Absolute, out var uri) &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) &&
        string.IsNullOrEmpty(uri.Fragment) &&
        IsLowerHexDigest(source.SourceArchiveDigest, "sha512:", 128) &&
        IsPackageContentHash(source.PackageContentHash);

    private static bool IsCanonicalValue(string? value) => !string.IsNullOrWhiteSpace(value) && value.IndexOfAny(['\t', '\r', '\n']) < 0;

    private static bool IsLowerHexDigest(string? value, string prefix, int hexLength)
    {
        if (value is null || !value.StartsWith(prefix, StringComparison.Ordinal) || value.Length != prefix.Length + hexLength)
        {
            return false;
        }
        foreach (var character in value.AsSpan(prefix.Length))
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    private static bool IsPackageContentHash(string? value)
    {
        if (value is null || !value.StartsWith("sha512-", StringComparison.Ordinal))
            return false;
        try
        {
            return Convert.FromBase64String(value["sha512-".Length..]).Length == 64;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task<int> VerifyRuntimesAsync(CandidateValidationEndpoints endpoints, ReleaseLockDocument releaseLock, CatalogDocument catalog, IReadOnlyDictionary<string, RuntimeBinding> runtimes, CandidateBundleImage supervisorImage, CancellationToken cancellationToken)
    {
        if (!endpoints.Services.TryGetValue("runtime-supervisor", out var endpoint))
            throw Failure("Candidate endpoints do not contain the Runtime Supervisor service.");

        using var status = await GetJsonAsync(Endpoint(endpoint, "/api/v1/runtime/status"), cancellationToken);
        var service = RequiredProperty(status.RootElement, "Service");
        RequireEqual("runtime-supervisor", RequiredString(service, "Id"), "runtime.status.service.Id");
        RequireEqual(releaseLock.ReleaseId, RequiredString(service, "ReleaseId"), "runtime.status.service.ReleaseId");
        if (!IsSha256(supervisorImage.ImageId))
            throw Failure("Candidate Runtime Supervisor image ID is not immutable.");

        var profiles = RequiredProperty(status.RootElement, "Profiles");
        if (profiles.ValueKind != JsonValueKind.Array)
            throw Failure("Runtime status profiles must be an array.");
        var byId = profiles.EnumerateArray().ToDictionary(static profile => RequiredString(profile, "Id"), static profile => profile.Clone(), StringComparer.Ordinal);

        var count = 0;
        foreach (var runtime in catalog.Runtimes.Where(static item => item.Availability.IsSelectable))
        {
            if (!byId.TryGetValue(runtime.Id, out var actual))
                throw Failure($"Runtime Supervisor does not report candidate profile '{runtime.Id}'.");
            if (!runtimes.TryGetValue(runtime.Id, out var binding))
                throw Failure($"Runtime '{runtime.Id}' has no deployment binding.");
            var image = binding.Image;
            var component = binding.PrimaryComponent;
            RequireEqual(component.ResolvedVersion, runtime.ResolvedVersion, $"catalog.runtime[{runtime.Id}].resolvedVersion");
            RequireEqual(runtime.ResolvedVersion, RequiredString(actual, "RuntimeVersion"), $"runtime[{runtime.Id}].RuntimeVersion");
            RequireEqual(image.ImageId, RequiredString(actual, "RuntimeImageId"), $"runtime[{runtime.Id}].RuntimeImageId");
            RequireEqual(image.ImageId, RequiredString(actual, "Image"), $"runtime[{runtime.Id}].Image");
            RequireEqual(runtime.Rid, RequiredString(actual, "Rid"), $"runtime[{runtime.Id}].Rid");
            RequireEqual(runtime.Architecture, RequiredString(actual, "Architecture"), $"runtime[{runtime.Id}].Architecture");
            if (!RequiredStrings(actual, "AllowedSecurityPolicyIds").Contains(runtime.SecurityPolicyId, StringComparer.Ordinal))
                throw Failure($"Runtime '{runtime.Id}' does not allow Catalog security policy '{runtime.SecurityPolicyId}'.");
            if (!RequiresCommitIdentity(runtime))
            {
                if (component.Digest is null || !IsSha256(component.Digest))
                    throw Failure($"Runtime component '{runtime.Id}' has no exact locked digest.");
                if (image.RuntimeCommit is not null || image.JitCommit is not null)
                {
                    throw Failure($"Candidate bundle must not claim CoreCLR commit identities for runtime '{runtime.Id}'.");
                }
                RequireEqual("not-applicable", RequiredString(actual, "RuntimeCommit"), $"runtime[{runtime.Id}].RuntimeCommit");
                RequireEqual("not-applicable", RequiredString(actual, "JitVersion"), $"runtime[{runtime.Id}].JitVersion");
                RequireEqual("not-applicable", RequiredString(actual, "JitCommit"), $"runtime[{runtime.Id}].JitCommit");
            }
            else
            {
                RequireEqual(runtime.ResolvedVersion, RequiredString(actual, "JitVersion"), $"runtime[{runtime.Id}].JitVersion");
                var expectedRuntimeCommit = Required(component.Commit, $"{runtime.Id}.commit");
                var expectedJitCommit = Required(component.JitCommit, $"{runtime.Id}.jitCommit");
                RequireEqual(expectedRuntimeCommit, Required(image.RuntimeCommit, $"bundle.images[{runtime.Id}].runtimeCommit"), $"bundle.images[{runtime.Id}].runtimeCommit", true);
                RequireEqual(expectedJitCommit, Required(image.JitCommit, $"bundle.images[{runtime.Id}].jitCommit"), $"bundle.images[{runtime.Id}].jitCommit", true);
                RequireEqual(expectedRuntimeCommit, RequiredString(actual, "RuntimeCommit"), $"runtime[{runtime.Id}].RuntimeCommit", true);
                RequireEqual(expectedJitCommit, RequiredString(actual, "JitCommit"), $"runtime[{runtime.Id}].JitCommit", true);
            }
            count++;
        }

        return count;
    }

    private async Task<T> GetAsync<T>(Uri uri, CancellationToken cancellationToken)
    {
        using var document = await GetJsonAsync(uri, cancellationToken);
        return document.Deserialize<T>(WireJsonOptions) ?? throw Failure($"Endpoint '{uri}' returned an empty JSON document.");
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, CancellationToken cancellationToken)
    {
        Exception? lastFailure = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await httpClient.GetAsync(uri, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                }

                lastFailure = new HttpRequestException($"Endpoint returned {(int)response.StatusCode} ({response.StatusCode}).", null, response.StatusCode);
                if (response.StatusCode is not (HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout))
                    throw lastFailure;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
            {
                lastFailure = exception;
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
            }
            catch (OperationCanceledException) when (lastFailure is not null)
            {
                throw Failure($"Candidate endpoint '{uri}' did not become ready: {lastFailure.Message}");
            }
        }
    }

    private static async Task<T> ReadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, CanonicalJsonOptions, cancellationToken) ?? throw Failure($"JSON document '{path}' is empty.");
    }

    private static LockedComponent Component(ReleaseLockDocument releaseLock, string id) => releaseLock.Components.TryGetValue(id, out var component) ? component : throw Failure($"Candidate lock is missing component '{id}'.");

    private static JsonElement RequiredProperty(JsonElement element, string propertyName) => element.TryGetProperty(propertyName, out var value) ? value : throw Failure($"JSON response is missing '{propertyName}'.");

    private static string RequiredString(JsonElement element, string propertyName)
    {
        var value = RequiredProperty(element, propertyName);
        return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw Failure($"JSON response field '{propertyName}' must be a non-empty string.");
    }

    private static string[] RequiredStrings(JsonElement element, string propertyName)
    {
        var value = RequiredProperty(element, propertyName);
        if (value.ValueKind != JsonValueKind.Array)
            throw Failure($"JSON response field '{propertyName}' must be an array.");
        var result = value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw Failure($"JSON response field '{propertyName}' must contain non-empty strings.")).ToArray();
        if (result.Length != result.Distinct(StringComparer.Ordinal).Count())
            throw Failure($"JSON response field '{propertyName}' contains duplicate values.");
        return result;
    }

    private static Uri Endpoint(string baseAddress, string path)
    {
        if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https"))
        {
            throw Failure($"Candidate endpoint '{baseAddress}' is not an absolute HTTP URI.");
        }
        return new Uri(endpoint, path);
    }

    private static string Required(string? value, string field) => !string.IsNullOrWhiteSpace(value) ? value : throw Failure($"Candidate lock field '{field}' is required.");

    private static void RequireEqual(string expected, string actual, string field, bool ignoreCase = false)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(expected, actual, comparison))
            throw Failure($"Candidate identity mismatch for {field}: expected '{expected}', actual '{actual}'.");
    }

    private static bool IsSha256(string value)
    {
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal))
            return false;
        foreach (var character in value.AsSpan(7))
        {
            if (character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                return false;
        }
        return true;
    }

    private static bool RequiresCommitIdentity(RuntimeManifest runtime) =>
        !string.Equals(runtime.Family, "netfx-clr-wine", StringComparison.Ordinal) &&
        !string.Equals(runtime.Family, "mono", StringComparison.Ordinal);

    private static ProfileUpdateValidationException Failure(string message) => new(message);

    private sealed record WorkerPlan(string WorkerId, string ProfileId, WorkerKind Kind);

    private sealed record DeploymentImageBinding(string Id, string? ComposeService, string? ToolchainId, string? ArtifactProcessorId, string? RuntimeId, IReadOnlyList<string> LockComponentIds)
    {
        public string? SelectorId => ToolchainId ?? ArtifactProcessorId ?? RuntimeId;
    }

    private sealed record WorkerBinding(string WorkerId, WorkerKind Kind, string EndpointProfileId, IReadOnlyList<string> ProfileIds, DeploymentImageBinding Definition, CandidateBundleImage Image, IReadOnlyList<LockedComponent> Components);

    private sealed record RuntimeBinding(DeploymentImageBinding Definition, CandidateBundleImage Image, LockedComponent PrimaryComponent, IReadOnlyList<LockedComponent> Components);

    private sealed record CandidateBindings(IReadOnlyList<WorkerBinding> Workers, IReadOnlyDictionary<string, RuntimeBinding> Runtimes, CandidateBundleImage SupervisorImage);

    private sealed record CandidateBundle
    {
        public required string ReleaseId { get; init; }
        public required CandidateBundleSource Source { get; init; }
        public required IReadOnlyList<CandidateBundleImage> Images { get; init; }
    }

    private sealed record CandidateBundleSource
    {
        public required string Revision { get; init; }
    }

    private sealed record CandidateBundleImage
    {
        public required string Id { get; init; }
        public required string ImageId { get; init; }
        public string? RuntimeCommit { get; init; }
        public string? JitCommit { get; init; }
    }
}
