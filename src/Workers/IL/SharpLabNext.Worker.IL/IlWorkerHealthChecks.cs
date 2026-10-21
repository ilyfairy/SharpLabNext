using System.Diagnostics;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.IL;

/// <summary>The isolated Mobius ilasm child can start.</summary>
public sealed class IlAssemblerHealthCheck(IlAssemblerProcess assembler) : ILanguageWorkerHealthCheck
{
    public async Task<HealthCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var health = await assembler.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        return new HealthCheckResult("mobius-ilasm", health.IsHealthy ? HealthStatus.Healthy : HealthStatus.Unhealthy, health.Message, timer.Elapsed);
    }
}

/// <summary>Every configured reference set and its runtime API are installed.</summary>
public sealed class IlReferenceSetHealthCheck(IlReferenceSetProvider referenceSets) : ILanguageWorkerHealthCheck
{
    public Task<HealthCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var health = referenceSets.CheckHealth();
        return Task.FromResult(new HealthCheckResult("reference-sets", health.IsHealthy ? HealthStatus.Healthy : HealthStatus.Unhealthy, health.Message, timer.Elapsed));
    }
}

/// <summary>The compiler's temporary directory is writable.</summary>
public sealed class IlStorageHealthCheck(IlWorkerSettings settings) : ILanguageWorkerHealthCheck
{
    public Task<HealthCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        try
        {
            Directory.CreateDirectory(settings.WorkRoot);
            var path = Path.Combine(settings.WorkRoot, $"health-{Guid.NewGuid():N}");
            File.WriteAllText(path, "ready");
            File.Delete(path);
            return Task.FromResult(new HealthCheckResult("temporary-storage", HealthStatus.Healthy, "The isolated compiler temporary directory is writable.", timer.Elapsed));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new HealthCheckResult("temporary-storage", HealthStatus.Unhealthy, "The isolated compiler temporary directory is unavailable.", timer.Elapsed));
        }
    }
}
