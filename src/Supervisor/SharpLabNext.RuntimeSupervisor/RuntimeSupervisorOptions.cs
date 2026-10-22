using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using SharpLabNext.RuntimeProfile.Sdk;

namespace SharpLabNext.RuntimeSupervisor;

internal static class RuntimeManagedLabelPolicy
{
    private static readonly HashSet<string> ReservedManagementLabels =
    [
        "com.sharplabnext.job-id",
        "com.sharplabnext.operation-id",
        "com.sharplabnext.release-id",
        "com.sharplabnext.resource-scope",
        "com.sharplabnext.created-at",
        "com.sharplabnext.materializer",
        "com.sharplabnext.traceparent",
        "com.sharplabnext.measurement-control",
        "com.sharplabnext.measurement-sidecar",
        "com.sharplabnext.target-container-id",
        "com.sharplabnext.runtime-measurement-probe"
    ];

    public static bool IsReservedManagementLabel(string value) =>
        ReservedManagementLabels.Contains(value);
}

public sealed class RuntimeSupervisorOptions
{
    public const string SectionName = "RuntimeSupervisor";

    public string DockerSocketPath { get; set; } = "/var/run/docker.sock";

    public string DockerApiVersion { get; set; } = "v1.47";

    public string ArtifactStoreBaseAddress { get; set; } = "http://artifact-store:8080";

    public string ContainerLabel { get; set; } = "com.sharplabnext.runtime-job";

    public string ResourceScope { get; set; } = "default";

    public int ArtifactLeaseSeconds { get; set; } = 300;

    public int ReaperIntervalSeconds { get; set; } = 30;

    public int StaleContainerSeconds { get; set; } = 900;

    public bool SessionReuseEnabled { get; set; } = true;

    public int SessionMaximumAgeSeconds { get; set; } = 600;

    public bool RequireDigestPinnedImages { get; set; } = true;

    public string? PromotionPreflightPlanSha256 { get; set; }

    public string? PromotionPreflightProfileSha256 { get; set; }

    public string? PromotionPreflightSourceRevision { get; set; }

    public string? MeasurementHelperImage { get; set; }

    public string? MeasurementHelperImageId { get; set; }

    public RuntimeSandboxOptions Sandbox { get; set; } = new();

    public List<RuntimeProfileOptions> Profiles { get; set; } = [];

    public string? ProfilesDirectory { get; set; }

    public List<RuntimeSecurityPolicyOptions> SecurityPolicies { get; set; } = [];

    public List<CompilerSandboxOptions> CompilerSandboxes { get; set; } = [];

    public void LoadProfilesFromDirectory()
    {
        if (string.IsNullOrWhiteSpace(ProfilesDirectory))
            return;
        var directory = Path.GetFullPath(ProfilesDirectory);
        if (!Directory.Exists(directory))
            throw new InvalidOperationException($"Runtime profile directory '{directory}' does not exist.");
        var files = Directory.EnumerateFiles(directory, "*.json", SearchOption.TopDirectoryOnly).OrderBy(static path => path, StringComparer.Ordinal).ToArray();
        if (files.Length == 0)
            throw new InvalidOperationException($"Runtime profile directory '{directory}' contains no JSON profiles.");

        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        var profiles = new List<RuntimeProfileOptions>(files.Length);
        var profileIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            RuntimeProfileOptions? profile;
            try
            {
                profile = JsonSerializer.Deserialize<RuntimeProfileOptions>(File.ReadAllBytes(file), jsonOptions);
            }
            catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"Runtime profile '{file}' is invalid: {exception.Message}", exception);
            }

            if (profile is null || string.IsNullOrWhiteSpace(profile.Id) || !profileIds.Add(profile.Id))
                throw new InvalidOperationException($"Runtime profile '{file}' has an empty or duplicate ID.");
            profiles.Add(profile);
        }

        var policies = new Dictionary<string, RuntimeSecurityPolicyOptions>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            foreach (var policy in profile.SecurityPolicies)
            {
                var configured = CopyPolicy(policy);
                if (policies.TryGetValue(configured.Id, out var existing) && !SamePolicy(existing, configured))
                    throw new InvalidOperationException($"Runtime security policy '{configured.Id}' is defined with conflicting values.");
                policies[configured.Id] = configured;
            }
        }

        Profiles = profiles;
        SecurityPolicies = policies.Values.OrderBy(static policy => policy.Id, StringComparer.Ordinal).ToList();
    }

    public RuntimeProfileOptions GetProfile(string id) =>
        Profiles.SingleOrDefault(profile => string.Equals(profile.Id, id, StringComparison.Ordinal)) ?? throw new KeyNotFoundException($"Runtime profile '{id}' is not installed.");

    public RuntimeSecurityPolicyOptions GetSecurityPolicy(string id) =>
        SecurityPolicies.SingleOrDefault(policy => string.Equals(policy.Id, id, StringComparison.Ordinal)) ?? throw new KeyNotFoundException($"Runtime security policy '{id}' is not installed.");

    private static RuntimeSecurityPolicyOptions CopyPolicy(RuntimeSecurityPolicyDefinition policy) => new() { Id = policy.Id, MemoryBytes = policy.MemoryBytes, NanoCpus = policy.NanoCpus, PidsLimit = policy.PidsLimit, MaximumDurationSeconds = policy.MaximumDurationSeconds, MaximumArtifactBytes = policy.MaximumArtifactBytes, MaximumOutputBytes = policy.MaximumOutputBytes, TmpfsBytes = policy.TmpfsBytes };

    private static bool SamePolicy(RuntimeSecurityPolicyDefinition left, RuntimeSecurityPolicyDefinition right) => left.Id == right.Id && left.MemoryBytes == right.MemoryBytes && left.NanoCpus == right.NanoCpus && left.PidsLimit == right.PidsLimit && left.MaximumDurationSeconds == right.MaximumDurationSeconds && left.MaximumArtifactBytes == right.MaximumArtifactBytes && left.MaximumOutputBytes == right.MaximumOutputBytes && left.TmpfsBytes == right.TmpfsBytes;
}

public sealed class RuntimeProfileOptions : RuntimeProfileDefinition;

public sealed class RuntimeSecurityPolicyOptions : RuntimeSecurityPolicyDefinition;

public sealed class RuntimeSupervisorOptionsValidator : IValidateOptions<RuntimeSupervisorOptions>
{
    public ValidateOptionsResult Validate(string? name, RuntimeSupervisorOptions options)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(options.DockerSocketPath) || (options.DockerSocketPath[0] != '/' && !Path.IsPathFullyQualified(options.DockerSocketPath)))
        {
            failures.Add("RuntimeSupervisor:DockerSocketPath must be an absolute path.");
        }

        if (!options.DockerApiVersion.StartsWith('v') || options.DockerApiVersion.Contains('/'))
        {
            failures.Add("RuntimeSupervisor:DockerApiVersion must use a value such as 'v1.47'.");
        }

        if (!Uri.TryCreate(options.ArtifactStoreBaseAddress, UriKind.Absolute, out var artifactStoreUri) || artifactStoreUri.Scheme is not ("http" or "https"))
        {
            failures.Add("RuntimeSupervisor:ArtifactStoreBaseAddress must be an absolute HTTP URI.");
        }

        if (string.IsNullOrWhiteSpace(options.ResourceScope) || options.ResourceScope.Length > 128 || options.ResourceScope.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.' or ':')))
        {
            failures.Add("RuntimeSupervisor:ResourceScope must be a stable label value of at most 128 characters.");
        }

        if (string.IsNullOrWhiteSpace(options.ContainerLabel) || options.ContainerLabel.Length > 128 || options.ContainerLabel.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '_' or '/')) || RuntimeManagedLabelPolicy.IsReservedManagementLabel(options.ContainerLabel))
        {
            failures.Add("RuntimeSupervisor:ContainerLabel must be a valid non-reserved Docker label key.");
        }

        ValidatePositive(options.ArtifactLeaseSeconds, nameof(options.ArtifactLeaseSeconds), failures);
        ValidatePositive(options.ReaperIntervalSeconds, nameof(options.ReaperIntervalSeconds), failures);
        ValidatePositive(options.StaleContainerSeconds, nameof(options.StaleContainerSeconds), failures);
        ValidatePositive(options.SessionMaximumAgeSeconds, nameof(options.SessionMaximumAgeSeconds), failures);
        ValidateDistinctIds(options.Profiles.Select(static profile => profile.Id), "runtime profile", failures);
        ValidateDistinctIds(options.SecurityPolicies.Select(static policy => policy.Id), "security policy", failures);
        ValidateDistinctIds(options.CompilerSandboxes.Select(static sandbox => sandbox.Id), "compiler sandbox", failures);
        if (options.ProfilesDirectory is not null && !Path.IsPathFullyQualified(options.ProfilesDirectory))
            failures.Add("RuntimeSupervisor:ProfilesDirectory must be an absolute path.");
        var promotionBindings = new object?[]
        {
            options.PromotionPreflightPlanSha256,
            options.PromotionPreflightProfileSha256,
            options.PromotionPreflightSourceRevision,
            options.MeasurementHelperImage,
            options.MeasurementHelperImageId
        };
        if (promotionBindings.Any(static value => value is null) && promotionBindings.Any(static value => value is not null))
        {
            failures.Add("Runtime promotion preflight plan/profile/helper identities and source revision must be configured together.");
        }
        if (options.PromotionPreflightPlanSha256 is not null && (!RuntimeProfileValidation.IsSha256(options.PromotionPreflightPlanSha256) || !RuntimeProfileValidation.IsSha256(options.PromotionPreflightProfileSha256) || !IsGitCommit(options.PromotionPreflightSourceRevision) || !IsRepositoryDigest(options.MeasurementHelperImage) || !RuntimeProfileValidation.IsSha256(options.MeasurementHelperImageId) || options.Profiles.Count != 1 || !options.RequireDigestPinnedImages || options.SessionReuseEnabled))
        {
            failures.Add("Runtime promotion preflight requires canonical digests, one immutable profile, and disabled session reuse.");
        }
        failures.AddRange(RuntimeSandboxPolicy.ValidateConfiguration(options.Sandbox));

        if (options.Profiles.Count == 0)
        {
            failures.Add("At least one runtime profile must be configured.");
        }

        if (options.SecurityPolicies.Count == 0)
        {
            failures.Add("At least one runtime security policy must be configured.");
        }

        foreach (var profile in options.Profiles)
        {
            failures.AddRange(RuntimeProfileValidation.Validate(profile, options.RequireDigestPinnedImages));
            foreach (var policyId in profile.AllowedSecurityPolicyIds)
            {
                if (!options.SecurityPolicies.Any(policy => string.Equals(policy.Id, policyId, StringComparison.Ordinal)))
                    failures.Add($"Runtime profile '{profile.Id}' allows missing security policy '{policyId}'.");
            }
        }

        foreach (var policy in options.SecurityPolicies)
            failures.AddRange(RuntimeProfileValidation.Validate(policy));

        foreach (var sandbox in options.CompilerSandboxes)
            failures.AddRange(CompilerSandboxOptions.Validate(sandbox, options.RequireDigestPinnedImages));
        var maximumRuntimeDuration = options.SecurityPolicies.Count == 0 ? 0 : options.SecurityPolicies.Max(static policy => policy.MaximumDurationSeconds);
        var maximumCompilerDuration = options.CompilerSandboxes.Count == 0 ? 0 : options.CompilerSandboxes.Max(static sandbox => sandbox.MaximumDurationSeconds);
        var maximumJobDuration = Math.Max(maximumRuntimeDuration, maximumCompilerDuration);
        if ((long)maximumJobDuration + options.ReaperIntervalSeconds >= options.StaleContainerSeconds)
        {
            failures.Add("RuntimeSupervisor:StaleContainerSeconds must exceed the maximum job duration plus one reaper interval.");
        }
        else if (options.SessionReuseEnabled && (long)options.SessionMaximumAgeSeconds + maximumJobDuration + options.ReaperIntervalSeconds >= options.StaleContainerSeconds)
        {
            failures.Add("RuntimeSupervisor:SessionMaximumAgeSeconds must leave enough time for one job and one reaper interval before StaleContainerSeconds.");
        }

        return failures.Count == 0
            ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static bool IsGitCommit(string? value) => value is { Length: 40 or 64 } &&
        value.All(static character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');

    private static bool IsRepositoryDigest(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsWhiteSpace))
            return false;
        const string marker = "@sha256:";
        var separator = value.LastIndexOf(marker, StringComparison.Ordinal);
        return separator > 0 && separator + marker.Length + 64 == value.Length &&
            RuntimeProfileValidation.IsSha256(value[(separator + 1)..]);
    }

    private static void ValidateDistinctIds(IEnumerable<string> ids, string description, List<string> failures)
    {
        var duplicates = ids.Where(static id => !string.IsNullOrWhiteSpace(id)).GroupBy(static id => id, StringComparer.Ordinal).Where(static group => group.Count() > 1).Select(static group => group.Key);
        failures.AddRange(duplicates.Select(id => $"Duplicate {description} ID '{id}'."));
    }

    private static void ValidatePositive(long value, string description, List<string> failures)
    {
        if (value <= 0)
        {
            failures.Add($"{description} must be positive.");
        }
    }

}

public sealed class CompilerSandboxOptions
{
    public string Id { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string ExpectedImageId { get; set; } = string.Empty;
    public List<string> Command { get; set; } = [];
    public int MaximumConcurrentJobs { get; set; } = 2;
    public long MemoryBytes { get; set; } = 512L * 1024 * 1024;
    public long NanoCpus { get; set; } = 1_000_000_000;
    public int PidsLimit { get; set; } = 64;
    public int MaximumDurationSeconds { get; set; } = 30;
    public int MaximumRequestBytes { get; set; } = 2 * 1024 * 1024;
    public int MaximumResponseBytes { get; set; } = 64 * 1024 * 1024;
    public int TmpfsBytes { get; set; } = 128 * 1024 * 1024;
    // As in runtime profiles: a Wine compiler (wine) runs against WinePrefixPath, as root when the image's prefix is root-owned.
    public string IsolationKind { get; set; } = RuntimeContainerIsolationKinds.Standard;
    public string ExecutionUser { get; set; } = RuntimeContainerExecutionUsers.NonRoot;
    public string? WinePrefixPath { get; set; }

    internal RuntimeContainerIsolationKind Isolation => RuntimeContainerIsolation.KindFor(IsolationKind, ExecutionUser) ?? throw new InvalidOperationException($"Compiler sandbox '{Id}' has an unsupported isolation.");

    public RuntimeSecurityPolicyOptions CreateSecurityPolicy() => new() { Id = $"compiler-sandbox-{Id}", MemoryBytes = MemoryBytes, NanoCpus = NanoCpus, PidsLimit = PidsLimit, MaximumDurationSeconds = MaximumDurationSeconds, MaximumArtifactBytes = MaximumRequestBytes, MaximumOutputBytes = MaximumResponseBytes, TmpfsBytes = TmpfsBytes };

    public static IReadOnlyList<string> Validate(CompilerSandboxOptions options, bool requireDigestPinnedImages)
    {
        ArgumentNullException.ThrowIfNull(options);
        var failures = new List<string>();
        var description = string.IsNullOrWhiteSpace(options.Id) ? "Compiler sandbox" : $"Compiler sandbox '{options.Id}'";
        if (string.IsNullOrWhiteSpace(options.Id) || options.Id.Length > 128 || options.Id.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')))
            failures.Add("Compiler sandbox IDs must contain only ASCII letters, digits, '-', '_' or '.'.");
        if (string.IsNullOrWhiteSpace(options.Image) || options.Image.Any(char.IsWhiteSpace) || options.Image.Contains('\0'))
            failures.Add($"{description} image is invalid.");
        if (!string.Equals(options.Image, options.ExpectedImageId, StringComparison.Ordinal))
            failures.Add($"{description} image and expected image identity must match.");
        if (requireDigestPinnedImages && !RuntimeProfileValidation.IsSha256(options.ExpectedImageId))
            failures.Add($"{description} must use a digest-pinned image ID.");
        if (options.Command.Count is < 1 or > 16 || options.Command.Any(static argument => string.IsNullOrWhiteSpace(argument) || argument.Length > 4096 || argument.Contains('\0')))
            failures.Add($"{description} command is invalid.");
        if (options.MaximumConcurrentJobs is < 1 or > 32)
            failures.Add($"{description} MaximumConcurrentJobs must be between 1 and 32.");
        if (options.MemoryBytes is < 64L * 1024 * 1024 or > 8L * 1024 * 1024 * 1024)
            failures.Add($"{description} MemoryBytes must be between 64 MiB and 8 GiB.");
        if (options.NanoCpus is < 100_000_000 or > 8_000_000_000)
            failures.Add($"{description} NanoCpus must be between 0.1 and 8 CPUs.");
        if (options.PidsLimit is < 8 or > 512)
            failures.Add($"{description} PidsLimit must be between 8 and 512.");
        if (options.MaximumDurationSeconds is < 1 or > 120)
            failures.Add($"{description} MaximumDurationSeconds must be between 1 and 120.");
        if (options.MaximumRequestBytes is < 64 * 1024 or > 16 * 1024 * 1024)
            failures.Add($"{description} MaximumRequestBytes must be between 64 KiB and 16 MiB.");
        if (options.MaximumResponseBytes is < 1024 * 1024 or > 256 * 1024 * 1024)
            failures.Add($"{description} MaximumResponseBytes must be between 1 MiB and 256 MiB.");
        if (options.TmpfsBytes < options.MaximumResponseBytes || options.TmpfsBytes > 512 * 1024 * 1024)
            failures.Add($"{description} TmpfsBytes must cover the response limit and cannot exceed 512 MiB.");
        var isolation = RuntimeContainerIsolation.KindFor(options.IsolationKind, options.ExecutionUser);
        if (isolation is null)
            failures.Add($"{description} isolation kind and execution user are not a supported combination.");
        else if (isolation == RuntimeContainerIsolationKind.Standard ? options.WinePrefixPath is not null : !RuntimeContainerIsolation.IsSafeWinePrefix(options.WinePrefixPath))
            failures.Add($"{description} needs a safe Wine prefix below /opt exactly when it uses Wine isolation.");
        return failures;
    }
}
