using System.Buffers;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.ArtifactStore.Client;
using SharpLabNext.Contracts;

namespace SharpLabNext.ArtifactWorker;

internal static class ArtifactFormatContract
{
    public const string ManagedPe = "dotnet-managed-pe-v1";
    public const string NetFxManagedPe = "dotnet-framework-managed-pe-v1";
    public const string NetFxMixedPe = "dotnet-framework-mixed-pe-v1";

    public static bool IsSupported(string artifactFormat) =>
        artifactFormat is ManagedPe or NetFxManagedPe or NetFxMixedPe;

    public static bool IsNetFx(string artifactFormat) =>
        artifactFormat is NetFxManagedPe or NetFxMixedPe;

    public static bool IsNetFxMixedPe(string artifactFormat) =>
        StringComparer.Ordinal.Equals(artifactFormat, NetFxMixedPe);

    // A managed .NET Framework artifact whose reference set needs runtime features (for example J# on its own CLR 2.0 Wine
    // prefix) only runs in that dedicated runtime; this worker renders it statically and never rewrites or verifies it.
    public static bool IsRuntimeBoundManagedPe(ArtifactManifest manifest) =>
        StringComparer.Ordinal.Equals(manifest.ArtifactFormat, NetFxManagedPe) && FrameworkReferenceSets.ById.GetValueOrDefault(manifest.ReferenceSetId) is { RequiredRuntimeFeatureTags.Count: > 0 };

    // An artifact that starts through a language runtime (for example DotCL) renders its processor assembly, which holds the
    // user's code, instead of the runtime entry; the runtime profile, not this worker, decides how it runs.
    public static bool IsRuntimeLauncherArtifact(ArtifactManifest manifest) =>
        ArtifactRuntimeLaunchers.LauncherId(manifest) is { } launcherId && manifest.MetadataFeatureTags.SequenceEqual([ArtifactRuntimeLaunchers.Tag(launcherId)], StringComparer.Ordinal);

    public static bool SupportsMetadataFeatures(ArtifactManifest manifest) => manifest.MetadataFeatureTags.Count == 0 || IsRuntimeLauncherArtifact(manifest);
}

internal sealed record FrameworkReferenceSetContract(string Id, string TargetFramework, string FrameworkVersion, IReadOnlyList<string> ArtifactFormats, IReadOnlyList<string> RequiredRuntimeFeatureTags)
{
    // CLR 2.0 serves .NET Framework 2.0 to 3.5; CLR 4 serves 4.x.
    public string MetadataVersion => Version.Parse(FrameworkVersion).Major < 4 ? "v2.0.50727" : "v4.0.30319";
}

/// <summary>The approved .NET Framework reference sets, generated from the catalog into profiles/generated/framework-reference-sets.json.</summary>
internal static class FrameworkReferenceSets
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IReadOnlyDictionary<string, FrameworkReferenceSetContract> ById { get; } = Load();

    private static Dictionary<string, FrameworkReferenceSetContract> Load()
    {
        using var stream = typeof(FrameworkReferenceSets).Assembly.GetManifestResourceStream("framework-reference-sets.json") ?? throw new InvalidOperationException("The framework reference set contract is not embedded.");
        var document = JsonSerializer.Deserialize<Document>(stream, JsonOptions) ?? throw new InvalidDataException("The framework reference set contract is empty.");
        return document.ReferenceSets.ToDictionary(static set => set.Id, StringComparer.Ordinal);
    }

    private sealed record Document(IReadOnlyList<FrameworkReferenceSetContract> ReferenceSets);
}

internal sealed record MaterializedArtifact(
    string RootPath,
    string AssemblyPath,
    string? PortablePdbPath,
    ArtifactManifest Manifest,
    ArtifactReferenceSet? ReferenceSet,
    string LeaseToken,
    IArtifactStoreClient StoreClient,
    string? ProcessorAssemblyPath = null) : IAsyncDisposable
{
    public async ValueTask DisposeAsync()
    {
        try
        {
            await StoreClient.ReleaseLeaseAsync(LeaseToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException) { }
        finally
        {
            TemporaryArtifactDirectory.Delete(RootPath);
        }
    }
}

internal sealed class ArtifactBundleMaterializer(IArtifactStoreClient storeClient, ArtifactWorkerSettings settings)
{
    public async Task<MaterializedArtifact> MaterializeAsync(ArtifactRef artifactRef, string operationId, CancellationToken cancellationToken)
    {
        var root = TemporaryArtifactDirectory.Create(settings.WorkRoot, operationId);
        string? leaseToken = null;
        try
        {
            var lease = await storeClient.AcquireLeaseAsync(artifactRef, $"artifacts-default:{operationId}", TimeSpan.FromMilliseconds(settings.Limits.MaxProcessorMilliseconds + 30_000), cancellationToken);
            leaseToken = lease.LeaseToken;
            var bundle = await storeClient.GetArtifactAsync(artifactRef, cancellationToken) ?? throw new ArtifactNotFoundException("The requested artifact was not found.");
            ValidateBundle(artifactRef, bundle, settings.Limits);

            var manifestEntries = bundle.Manifest.Files.ToDictionary(static file => file.Path, StringComparer.Ordinal);
            string? assemblyPath = null;
            string? pdbPath = null;
            string? processorAssemblyPath = null;
            foreach (var entry in bundle.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ShouldMaterialize(entry))
                    continue;
                var destination = TemporaryArtifactDirectory.ResolvePath(root, entry.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await DownloadAndVerifyAsync(artifactRef, entry, destination, manifestEntries[entry.Path], cancellationToken);
                if (StringComparer.Ordinal.Equals(entry.Path, bundle.Manifest.EntryAssembly))
                    assemblyPath = destination;
                if (StringComparer.Ordinal.Equals(entry.Role, ArtifactFileRoles.ProcessorAssembly))
                    processorAssemblyPath = destination;
                if (entry.Role == "portable-pdb" || Path.GetExtension(entry.Path).Equals(".pdb", StringComparison.OrdinalIgnoreCase))
                {
                    pdbPath ??= destination;
                }
            }

            if (assemblyPath is null)
                throw new ArtifactRequestValidationException("The artifact entry assembly is unavailable.");
            if (ArtifactFormatContract.IsRuntimeBoundManagedPe(bundle.Manifest))
                ValidateMaterializedRuntimeBoundPe(bundle.Manifest, FrameworkReferenceSets.ById[bundle.Manifest.ReferenceSetId], assemblyPath);
            settings.ReferenceSets.TryGetValue(bundle.Manifest.ReferenceSetId, out var referenceSet);
            return new MaterializedArtifact(root, assemblyPath, pdbPath, bundle.Manifest, referenceSet, leaseToken, storeClient, processorAssemblyPath);
        }
        catch
        {
            if (leaseToken is not null)
            {
                try
                {
                    await storeClient.ReleaseLeaseAsync(leaseToken, CancellationToken.None);
                }
                catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException) { }
            }
            TemporaryArtifactDirectory.Delete(root);
            throw;
        }
    }

    private async Task DownloadAndVerifyAsync(ArtifactRef artifactRef, ArtifactBundleEntry entry, string destination, ArtifactFileDescriptor manifestFile, CancellationToken cancellationToken)
    {
        await using var response = await storeClient.OpenArtifactFileReadAsync(artifactRef, entry.Path, cancellationToken);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        long total = 0;
        try
        {
            while (true)
            {
                var read = await response.Content.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    break;
                total = checked(total + read);
                if (total > manifestFile.Size || total > settings.Limits.MaxArtifactBytes)
                    throw new ArtifactRequestValidationException("An artifact file exceeded its declared size.");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            await output.FlushAsync(cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        var actualDigest = Convert.ToHexStringLower(hash.GetHashAndReset());
        var expectedDigest = ArtifactStoreProtocol.GetDigest(entry.ContentRef);
        if (total != entry.Size || total != manifestFile.Size || !StringComparer.Ordinal.Equals(actualDigest, expectedDigest) || !StringComparer.Ordinal.Equals(entry.Digest, manifestFile.Digest))
        {
            throw new ArtifactRequestValidationException("Artifact content failed integrity validation.");
        }
    }

    private static bool ShouldMaterialize(ArtifactBundleEntry entry) => entry.Role is ArtifactFileRoles.RuntimeAsset or ArtifactFileRoles.ProcessorAssembly || Path.GetExtension(entry.Path).ToLowerInvariant() is ".dll" or ".exe" or ".winmd" or ".pdb";

    private static void ValidateBundle(ArtifactRef requestedRef, ArtifactBundleDescriptor bundle, ArtifactProcessorLimits limits)
    {
        try
        {
            ArtifactIdentity.Validate(bundle.Manifest);
        }
        catch (ArgumentException exception)
        {
            throw new ArtifactRequestValidationException($"The artifact manifest is invalid: {exception.Message}");
        }
        if (bundle.Manifest.ArtifactId != requestedRef)
            throw new ArtifactRequestValidationException("The artifact manifest identity does not match the request.");
        if (!ArtifactFormatContract.IsSupported(bundle.Manifest.ArtifactFormat))
            throw new ArtifactRequestValidationException("The artifact format is not supported by this processor.");
        if (!ArtifactFormatContract.SupportsMetadataFeatures(bundle.Manifest))
            throw new ArtifactRequestValidationException("The artifact requires a specialized metadata processor.");
        if (ArtifactFormatContract.IsNetFx(bundle.Manifest.ArtifactFormat))
            ValidateNetFxManifest(bundle.Manifest);
        if (bundle.Manifest.Files.Count is 0 || bundle.Manifest.Files.Count > limits.MaxArtifactFiles)
            throw new ArtifactRequestValidationException("The artifact file count exceeds the configured limit.");
        if (bundle.Entries.Count != bundle.Manifest.Files.Count)
            throw new ArtifactRequestValidationException("The artifact bundle is incomplete.");

        var manifestByPath = bundle.Manifest.Files.ToDictionary(static file => file.Path, StringComparer.Ordinal);
        long totalSize = 0;
        foreach (var entry in bundle.Entries)
        {
            if (!manifestByPath.TryGetValue(entry.Path, out var manifestFile) || manifestFile.Size != entry.Size || !StringComparer.Ordinal.Equals(manifestFile.Digest, entry.Digest) || !StringComparer.Ordinal.Equals(entry.Digest, entry.ContentRef.Value) || !StringComparer.Ordinal.Equals(manifestFile.Role, entry.Role))
            {
                throw new ArtifactRequestValidationException("The artifact bundle does not match its manifest.");
            }
            if (entry.Size > limits.MaxArtifactBytes - totalSize)
                throw new ArtifactRequestValidationException("The artifact exceeds the configured size limit.");
            totalSize += entry.Size;
        }
        if (totalSize > limits.MaxArtifactBytes)
            throw new ArtifactRequestValidationException("The artifact exceeds the configured size limit.");

        var processorAssemblies = bundle.Manifest.Files.Where(static file => StringComparer.Ordinal.Equals(file.Role, ArtifactFileRoles.ProcessorAssembly)).ToArray();
        if (processorAssemblies.Length > 1)
            throw new ArtifactRequestValidationException("The artifact contains multiple processor assemblies.");
        if (processorAssemblies.Length != 0 && !ArtifactFormatContract.IsRuntimeLauncherArtifact(bundle.Manifest))
            throw new ArtifactRequestValidationException("The artifact processor assembly is not covered by an approved metadata contract.");
        if (processorAssemblies.Length == 1 && processorAssemblies[0].Size > limits.MaxAssemblyBytes)
            throw new ArtifactRequestValidationException("The processor assembly is invalid or too large.");

        var assembly = bundle.Manifest.Files.FirstOrDefault(file => StringComparer.Ordinal.Equals(file.Path, bundle.Manifest.EntryAssembly));
        if (assembly is null || assembly.Size > limits.MaxAssemblyBytes || Path.GetExtension(assembly.Path).ToLowerInvariant() is not (".dll" or ".exe"))
        {
            throw new ArtifactRequestValidationException("The artifact entry assembly is invalid or too large.");
        }
        if (bundle.Manifest.Files.Any(file => Path.GetExtension(file.Path).Equals(".pdb", StringComparison.OrdinalIgnoreCase) && file.Size > limits.MaxPortablePdbBytes))
        {
            throw new ArtifactRequestValidationException("The portable PDB exceeds the configured size limit.");
        }
    }

    private static void ValidateNetFxManifest(ArtifactManifest manifest)
    {
        var mixedPe = ArtifactFormatContract.IsNetFxMixedPe(manifest.ArtifactFormat);
        var contract = FrameworkReferenceSets.ById.GetValueOrDefault(manifest.ReferenceSetId);
        // A managed artifact names exactly the runtime features of its reference set; C++/CLI leaves them to the catalog.
        var runtimeFeatures = manifest.RuntimeRequirement.RequiredRuntimeFeatureTags;
        if (contract is null ||
            !contract.ArtifactFormats.Contains(manifest.ArtifactFormat, StringComparer.Ordinal) ||
            !StringComparer.Ordinal.Equals(manifest.TargetFramework, contract.TargetFramework) ||
            !StringComparer.Ordinal.Equals(manifest.RuntimeRequirement.Family, "netfx-clr-wine") ||
            manifest.RuntimeRequirement.Frameworks.Count != 1 ||
            !StringComparer.Ordinal.Equals(manifest.RuntimeRequirement.Frameworks[0].Name, ".NETFramework") ||
            !StringComparer.Ordinal.Equals(manifest.RuntimeRequirement.Frameworks[0].MinimumVersion, contract.FrameworkVersion) ||
            (mixedPe ? runtimeFeatures.Except(contract.RequiredRuntimeFeatureTags, StringComparer.Ordinal).Any() : !runtimeFeatures.SequenceEqual(contract.RequiredRuntimeFeatureTags, StringComparer.Ordinal)))
        {
            throw new ArtifactRequestValidationException("The artifact does not match an approved exact .NET Framework contract.");
        }
        if (mixedPe && (!StringComparer.Ordinal.Equals(manifest.RuntimeRequirement.Architecture, "x64") || !Path.GetExtension(manifest.EntryAssembly).Equals(".exe", StringComparison.OrdinalIgnoreCase) || manifest.EntryPoint is not null || manifest.Metadata is null || !manifest.Metadata.TryGetValue("mixedMode", out var mixedMode) || !StringComparer.Ordinal.Equals(mixedMode, "true")))
        {
            throw new ArtifactRequestValidationException("The C++/CLI artifact does not match the approved x64 mixed-PE contract.");
        }
        if (!mixedPe)
        {
            var expectedExtension = manifest.OutputKind == BuildOutputKind.Library ? ".dll" : ".exe";
            var hasExpectedEntryPoint = manifest.OutputKind == BuildOutputKind.Library
                ? manifest.EntryPoint is null : !string.IsNullOrWhiteSpace(manifest.EntryPoint);
            // Dedicated framework runtimes are x64 Wine prefixes that only start executables.
            var runtimeBound = contract.RequiredRuntimeFeatureTags.Count != 0;
            if (manifest.RuntimeRequirement.Architecture is not ("anycpu" or "x64") || !Path.GetExtension(manifest.EntryAssembly).Equals(expectedExtension, StringComparison.OrdinalIgnoreCase) || !hasExpectedEntryPoint ||
                runtimeBound && (!StringComparer.Ordinal.Equals(manifest.RuntimeRequirement.Architecture, "x64") || manifest.OutputKind == BuildOutputKind.Library))
            {
                throw new ArtifactRequestValidationException("The managed .NET Framework artifact does not match the approved application contract.");
            }
        }
    }

    private static void ValidateMaterializedRuntimeBoundPe(ArtifactManifest manifest, FrameworkReferenceSetContract contract, string assemblyPath)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var peReader = new PEReader(stream);
            var headers = peReader.PEHeaders;
            if (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader?.Magic != PEMagic.PE32Plus || headers.CorHeader is null || (headers.CorHeader.Flags & CorFlags.ILOnly) == 0 || (headers.CorHeader.Flags & CorFlags.NativeEntryPoint) != 0 || (headers.CorHeader.Flags & CorFlags.Requires32Bit) != 0 || (headers.CorHeader.Flags & CorFlags.Prefers32Bit) != 0 || !peReader.HasMetadata)
            {
                throw new BadImageFormatException();
            }

            var metadata = peReader.GetMetadataReader();
            if (!metadata.IsAssembly || !StringComparer.Ordinal.Equals(metadata.MetadataVersion, contract.MetadataVersion))
            {
                throw new BadImageFormatException();
            }

            var entryPointToken = headers.CorHeader.EntryPointTokenOrRelativeVirtualAddress;
            if (entryPointToken == 0)
                throw new BadImageFormatException();
            var entryPointHandle = MetadataTokens.EntityHandle(entryPointToken);
            if (entryPointHandle.Kind != HandleKind.MethodDefinition)
                throw new BadImageFormatException();
            var method = metadata.GetMethodDefinition((MethodDefinitionHandle)entryPointHandle);
            var declaringType = metadata.GetTypeDefinition(method.GetDeclaringType());
            var typeName = metadata.GetString(declaringType.Name);
            var typeNamespace = metadata.GetString(declaringType.Namespace);
            var methodName = metadata.GetString(method.Name);
            var actualEntryPoint = string.IsNullOrEmpty(typeNamespace)
                ? $"{typeName}::{methodName}" : $"{typeNamespace}.{typeName}::{methodName}";
            if (!StringComparer.Ordinal.Equals(manifest.EntryPoint, actualEntryPoint))
                throw new BadImageFormatException();
        }
        catch (Exception exception) when (exception is BadImageFormatException or IOException or InvalidOperationException or ArgumentException)
        {
            throw new ArtifactRequestValidationException($"The entry assembly is not an AMD64 PE32+ IL-only {contract.MetadataVersion} executable with the declared managed entry point.");
        }
    }
}

internal static class TemporaryArtifactDirectory
{
    private const int MaximumDeleteAttempts = 6;

    public static string Create(string configuredRoot, string operationId)
    {
        var root = Path.GetFullPath(configuredRoot);
        Directory.CreateDirectory(root);
        var safeOperation = operationId.All(static value => char.IsAsciiLetterOrDigit(value) || value is '_' or '-')
            ? operationId : throw new ArtifactRequestValidationException("The operation ID is invalid.");
        var path = ResolvePath(root, $"job-{safeOperation}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    public static string ResolvePath(string root, string relativePath)
    {
        var normalized = ArtifactPath.Normalize(relativePath);
        var rootWithSeparator = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var result = Path.GetFullPath(Path.Combine(rootWithSeparator, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!result.StartsWith(rootWithSeparator, StringComparison.Ordinal))
            throw new ArtifactRequestValidationException("An artifact path escaped the temporary root.");
        return result;
    }

    public static void Delete(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && attempt < MaximumDeleteAttempts)
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(25 * attempt));
            }
        }
    }
}
