using System.Diagnostics;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Worker.FSharp.Compiler;

namespace SharpLabNext.Worker.FSharp;

/// <summary>The loaded FSharp.Compiler.Service and FSharp.Core match the pinned identity.</summary>
public sealed class FSharpCompilerIdentityHealthCheck(FSharpWorkerSettings settings) : ILanguageWorkerHealthCheck
{
    public Task<HealthCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var healthy = settings.Identity.CompilerVersion == FSharpCompilerFacade.CompilerVersion &&
            FSharpCompilerFacade.LoadedCompilerVersion == FSharpCompilerFacade.CompilerVersion &&
            settings.Identity.FSharpCorePackageVersion == FSharpCompilerFacade.FSharpCorePackageVersion;
        var message = healthy ? $"FSharp.Compiler.Service {FSharpCompilerFacade.CompilerVersion} and FSharp.Core {FSharpCompilerFacade.FSharpCorePackageVersion} are pinned." : "The loaded F# compiler identity is not approved.";
        return Task.FromResult(new HealthCheckResult("fsharp-compiler-identity", healthy ? HealthStatus.Healthy : HealthStatus.Unhealthy, message, timer.Elapsed));
    }
}

/// <summary>Every configured reference set is installed.</summary>
public sealed class FSharpReferenceSetHealthCheck(FSharpReferenceSetProvider referenceSets) : ILanguageWorkerHealthCheck
{
    public async Task<HealthCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var health = await referenceSets.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        return new HealthCheckResult("reference-sets", health.IsHealthy ? HealthStatus.Healthy : HealthStatus.Unhealthy, health.Message, timer.Elapsed);
    }
}

public sealed class FSharpReferenceSetWarmupService(FSharpReferenceSetProvider referenceSets, ILogger<FSharpReferenceSetWarmupService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var health = await referenceSets.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        if (!health.IsHealthy)
            FSharpWorkerLog.ReferenceSetPreflightFailed(logger, health.Message);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
