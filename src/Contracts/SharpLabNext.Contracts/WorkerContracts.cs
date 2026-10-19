using System.Text.Json.Serialization;

namespace SharpLabNext.Contracts;

public sealed record NegotiateRequest(string CallerServiceId, string ExpectedReleaseId, string? ExpectedWorkerImageId, IReadOnlyList<ProtocolVersion> SupportedProtocolVersions, IReadOnlyList<string> RequiredCapabilities);

public sealed record DescribeRequest(string CallerServiceId, string? ExpectedReleaseId = null);

public sealed record HealthRequest(bool IncludeChecks = true);

public sealed record WorkerDescriptor(
    ServiceIdentity Service,
    string InstanceId,
    WorkerKind WorkerKind,
    string WorkerImageId,
    ProtocolVersion NegotiatedProtocol,
    IReadOnlyList<ProtocolVersion> SupportedProtocolVersions,
    IReadOnlyList<WorkerCapabilityDescriptor> Capabilities,
    IReadOnlyList<string> ProfileIds,
    DateTimeOffset StartedAtUtc,
    IReadOnlyDictionary<string, string>? Identity = null,
    IReadOnlyList<ReferenceSetInfo>? ReferenceSets = null);

/// <summary>A reference set a worker has installed; Version is the reference package version.</summary>
public sealed record ReferenceSetInfo(string Id, string TargetFramework, string Version);

public sealed record WorkerCapabilityDescriptor(string Id, int ContractVersion, bool Available, IReadOnlyList<string> ProfileIds, string? UnavailableReason = null);

public sealed record HealthResponse(HealthStatus Status, string ServiceId, string InstanceId, ProtocolVersion Protocol, DateTimeOffset TimestampUtc, IReadOnlyList<HealthCheckResult> Checks);

public sealed record HealthCheckResult(string Name, HealthStatus Status, string? PublicMessage, TimeSpan? Duration);

[JsonConverter(typeof(KebabCaseJsonStringEnumConverter<WorkerKind>))]
public enum WorkerKind
{
    Toolchain,
    ArtifactProcessor,
    RuntimeSupervisor
}

[JsonConverter(typeof(KebabCaseJsonStringEnumConverter<HealthStatus>))]
public enum HealthStatus
{
    Healthy,
    Degraded,
    Unhealthy
}
