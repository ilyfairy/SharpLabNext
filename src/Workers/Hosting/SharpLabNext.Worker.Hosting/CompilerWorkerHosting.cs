using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Observability;

namespace SharpLabNext.Worker.Hosting;

/// <summary>Hosting shared by the in-repository language workers: their manifest, identity, observability and build telemetry.</summary>
public static class CompilerWorkerHosting
{
    /// <summary>
    /// Registers a compiler worker from its <c>language-worker.json</c> (next to the worker) and the standard configuration
    /// (<c>ReleaseId</c>, <c>Worker:*</c>, over the generated compiler pins), with SharpLabNext observability and build metrics.
    /// A compiler built into the worker passes <paramref name="builtInCompiler"/>, which the configuration can only confirm.
    /// </summary>
    public static LanguageWorkerCapabilityManifest AddSharpLabNextCompilerWorker<TToolchain>(this WebApplicationBuilder builder, IReadOnlyList<ReferenceSetInfo> referenceSets, ToolchainCompiler? builtInCompiler = null)
        where TToolchain : class, ICompilerToolchain
    {
        ArgumentNullException.ThrowIfNull(builder);
        WorkerConfiguration.AddCompilerPins(builder.Configuration);
        var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "language-worker.json"));
        var identity = builtInCompiler is null ? CompilerWorkerIdentity.FromConfiguration(builder.Configuration) : CompilerWorkerIdentity.FromConfiguration(builder.Configuration, builtInCompiler);
        var service = new ServiceIdentity(manifest.WorkerId, ServiceKind.ToolchainWorker, identity.ReleaseId, ProtocolVersion.WorkerV1, manifest.Capabilities, "ready");
        builder.AddSharpLabNextObservability(service.Id, service.ReleaseId);
        builder.Services.AddSingleton<ILanguageWorkerBuildTelemetry, SharpLabNextBuildTelemetry>();
        builder.Services.AddSharpLabNextCompilerWorker<TToolchain>(service, manifest, LanguageWorkerHostMetadata.Create(service.Id, identity.WorkerImageId, referenceSets, CompilerIdentity(identity)), identity);
        return manifest;
    }

    // A worker with one pinned compiler reports it in describe; per-toolchain pins are reported with each build.
    private static Dictionary<string, string>? CompilerIdentity(CompilerWorkerIdentity identity)
    {
        if (identity.CompilerVersion is not { } version)
            return null;
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["compilerVersion"] = version };
        if (identity.CompilerCommit is { } commit)
            values["compilerCommit"] = commit;
        return values;
    }
}

internal sealed class SharpLabNextBuildTelemetry : ILanguageWorkerBuildTelemetry
{
    public void RecordBuild(string languageId, string toolchainId, TimeSpan duration, LanguageWorkerBuildOutcome outcome) =>
        SharpLabNextTelemetry.Metrics.RecordBuild(languageId, toolchainId, duration, outcome switch
        {
            LanguageWorkerBuildOutcome.Succeeded => SharpLabNextTelemetryOutcome.Succeeded,
            LanguageWorkerBuildOutcome.Cancelled => SharpLabNextTelemetryOutcome.Cancelled,
            LanguageWorkerBuildOutcome.TimedOut => SharpLabNextTelemetryOutcome.TimedOut,
            LanguageWorkerBuildOutcome.Overloaded => SharpLabNextTelemetryOutcome.Overloaded,
            LanguageWorkerBuildOutcome.OutOfMemory => SharpLabNextTelemetryOutcome.OutOfMemory,
            LanguageWorkerBuildOutcome.Crashed => SharpLabNextTelemetryOutcome.Crashed,
            _ => SharpLabNextTelemetryOutcome.Failed
        }, cacheHit: false);
}
