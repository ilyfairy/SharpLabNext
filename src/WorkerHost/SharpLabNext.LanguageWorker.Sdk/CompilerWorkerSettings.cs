using System.Globalization;
using Microsoft.Extensions.Configuration;
using SharpLabNext.Contracts;

namespace SharpLabNext.LanguageWorker.Sdk;

/// <summary>Reads the standard worker configuration: the top-level <c>ReleaseId</c> and the <c>Worker</c> section.</summary>
public static class WorkerConfiguration
{
    public const string SectionName = "Worker";

    public static IConfigurationSection Section(IConfiguration configuration) => configuration.GetSection(SectionName);

    /// <summary>A bounded identity string (release, compiler version, image identity).</summary>
    public static string RequiredIdentity(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128 || value.Any(static character => char.IsControl(character)))
            throw new InvalidOperationException($"Configuration value '{key}' is required and must be a bounded identity string.");
        return value;
    }

    public static string? OptionalCommit(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value.Length != 40 || value.Any(static character => !char.IsAsciiHexDigit(character)))
            throw new InvalidOperationException($"Configuration value '{key}' must be empty or a 40-character Git commit.");
        return value;
    }

    /// <summary>An absolute host path; environment variables are expanded.</summary>
    public static string AbsolutePath(string? value, string fallback, string key)
    {
        var expanded = Environment.ExpandEnvironmentVariables(string.IsNullOrWhiteSpace(value) ? fallback : value);
        if (!Path.IsPathFullyQualified(expanded) || expanded.Contains('\0'))
            throw new InvalidOperationException($"Configuration value '{key}' must be an absolute host path.");
        return Path.GetFullPath(expanded);
    }

    public static int BoundedInt(string? value, int fallback, int minimum, int maximum, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"Configuration value '{key}' must be between {minimum} and {maximum}.");
        return parsed;
    }

    public static long BoundedLong(string? value, long fallback, long minimum, long maximum, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"Configuration value '{key}' must be between {minimum} and {maximum}.");
        return parsed;
    }
}

/// <summary>Who built an artifact: the release, the pinned compiler and the worker image (<c>ReleaseId</c>, <c>Worker:CompilerVersion</c>, <c>Worker:CompilerCommit</c>, <c>Worker:WorkerImageId</c>).</summary>
public sealed record CompilerWorkerIdentity(string ReleaseId, string CompilerVersion, string? CompilerCommit, string WorkerImageId)
{
    public static CompilerWorkerIdentity FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = WorkerConfiguration.Section(configuration);
        return new CompilerWorkerIdentity(
            WorkerConfiguration.RequiredIdentity(configuration["ReleaseId"] ?? "content", "ReleaseId"),
            WorkerConfiguration.RequiredIdentity(section["CompilerVersion"], "Worker:CompilerVersion"),
            WorkerConfiguration.OptionalCommit(section["CompilerCommit"], "Worker:CompilerCommit"),
            WorkerConfiguration.RequiredIdentity(section["WorkerImageId"] ?? $"sha256:{new string('0', 64)}", "Worker:WorkerImageId"));
    }

    /// <summary>The identity of one build; the endpoint has already checked that the request targets this worker.</summary>
    public BuildIdentity CreateBuildIdentity(BuildRequest request) => new(ReleaseId, request.Workspace.LanguageId, request.ToolchainId, CompilerVersion, CompilerCommit, request.ReferenceSetId, WorkerImageId);
}

/// <summary>Bounds for one external compiler process (<c>Worker:MaximumProcessOutputBytes</c> and friends).</summary>
public sealed record CompilerProcessLimits(int MaximumProcessOutputBytes, long MaximumProcessWorkingSetBytes, int MaximumDiagnostics, int MemoryPollIntervalMilliseconds)
{
    public static CompilerProcessLimits Default { get; } = new(1024 * 1024, 512L * 1024 * 1024, 100, 25);

    public static CompilerProcessLimits FromConfiguration(IConfiguration configuration, CompilerProcessLimits? defaults = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        defaults ??= Default;
        var section = WorkerConfiguration.Section(configuration);
        return new CompilerProcessLimits(
            WorkerConfiguration.BoundedInt(section["MaximumProcessOutputBytes"], defaults.MaximumProcessOutputBytes, 4 * 1024, 16 * 1024 * 1024, "Worker:MaximumProcessOutputBytes"),
            WorkerConfiguration.BoundedLong(section["MaximumProcessWorkingSetBytes"], defaults.MaximumProcessWorkingSetBytes, 64L * 1024 * 1024, 8L * 1024 * 1024 * 1024, "Worker:MaximumProcessWorkingSetBytes"),
            WorkerConfiguration.BoundedInt(section["MaximumDiagnostics"], defaults.MaximumDiagnostics, 1, 1_000, "Worker:MaximumDiagnostics"),
            WorkerConfiguration.BoundedInt(section["MemoryPollIntervalMilliseconds"], defaults.MemoryPollIntervalMilliseconds, 10, 1_000, "Worker:MemoryPollIntervalMilliseconds"));
    }
}
