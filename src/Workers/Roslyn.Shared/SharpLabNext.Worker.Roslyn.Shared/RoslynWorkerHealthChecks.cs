using System.Diagnostics;
using System.Reflection;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.Roslyn;

internal static class RoslynCompilerIdentity
{
    private const string CommitHashAttributeName = "Microsoft.CodeAnalysis.CommitHashAttribute";

    public static string? GetCommit(Assembly assembly) => assembly.GetCustomAttributesData().Where(static attribute => attribute.AttributeType.FullName == CommitHashAttributeName).SelectMany(static attribute => attribute.ConstructorArguments).Select(static argument => argument.Value as string).FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));

    public static bool Matches(RoslynWorkerIdentity expected, string loadedVersion, string? loadedCommit) =>
        StringComparer.Ordinal.Equals(loadedVersion, expected.CompilerVersion) &&
        (string.IsNullOrWhiteSpace(expected.CompilerCommit) || StringComparer.OrdinalIgnoreCase.Equals(loadedCommit, expected.CompilerCommit));

    public static void Ensure(RoslynWorkerIdentity expected, string compilerName, string loadedVersion, string? loadedCommit)
    {
        if (Matches(expected, loadedVersion, loadedCommit))
            return;

        throw new CompilerIdentityMismatchException($"Configured Roslyn {expected.CompilerVersion} ({expected.CompilerCommit ?? "any commit"}) does not match loaded {compilerName} {loadedVersion} ({loadedCommit ?? "commit unavailable"}).");
    }
}

/// <summary>The loaded C# and Visual Basic compilers match the configured Roslyn version and commit.</summary>
public sealed class RoslynCompilerIdentityHealthCheck(RoslynWorkerIdentity identity) : ILanguageWorkerHealthCheck
{
    public Task<HealthCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var compilerIdentities = new List<(string Language, string Version, string? Commit)>();
        if (identity.SupportsLanguage("csharp"))
            compilerIdentities.Add(("C#", CSharpBuildService.GetLoadedCompilerVersion(), CSharpBuildService.GetLoadedCompilerCommit()));
        if (identity.SupportsLanguage("visual-basic"))
            compilerIdentities.Add(("Visual Basic", VisualBasicBuildService.GetLoadedCompilerVersion(), VisualBasicBuildService.GetLoadedCompilerCommit()));

        var healthy = compilerIdentities.Count > 0 && compilerIdentities.All(loaded => RoslynCompilerIdentity.Matches(identity, loaded.Version, loaded.Commit));
        var loadedDescription = string.Join(", ", compilerIdentities.Select(static loaded => $"{loaded.Language} {loaded.Version} ({loaded.Commit ?? "commit unavailable"})"));
        var message = healthy ? $"Roslyn compiler identity is loaded: {loadedDescription}." : $"Configured Roslyn {identity.CompilerVersion} ({identity.CompilerCommit ?? "any commit"}) does not match loaded compiler identities: {loadedDescription}.";
        return Task.FromResult(new HealthCheckResult("roslyn-compiler-identity", healthy ? HealthStatus.Healthy : HealthStatus.Unhealthy, message, timer.Elapsed));
    }
}

/// <summary>Every configured reference set is installed.</summary>
public sealed class RoslynReferenceSetHealthCheck(ReferenceSetProvider referenceSets) : ILanguageWorkerHealthCheck
{
    public async Task<HealthCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var health = await referenceSets.CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        return new HealthCheckResult("reference-sets", health.IsHealthy ? HealthStatus.Healthy : HealthStatus.Unhealthy, health.Message, timer.Elapsed);
    }
}
