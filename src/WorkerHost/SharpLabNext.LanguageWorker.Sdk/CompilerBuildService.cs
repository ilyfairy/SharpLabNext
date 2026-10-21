using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharpLabNext.Contracts;

namespace SharpLabNext.LanguageWorker.Sdk;

/// <summary>
/// The language-specific part of a compiler worker: which workspaces it accepts and how it compiles one. The SDK owns the
/// rest (deadline, workspace validation, build identity, result shapes, artifact envelope, telemetry).
/// </summary>
public interface ICompilerToolchain
{
    WorkspacePolicy WorkspacePolicy { get; }

    Task<CompileOutcome> CompileAsync(CompileContext context, CancellationToken cancellationToken);
}

public sealed record CompileContext(BuildRequest Request, ValidatedWorkspace Workspace, BuildIdentity Identity);

/// <summary>The compiler's verdict; a successful compilation returns the artifact it produced.</summary>
public sealed record CompileOutcome(bool Succeeded, IReadOnlyList<Diagnostic> Diagnostics, LanguageArtifactDefinition? Artifact = null)
{
    /// <summary>How an Artifact build reports a failure (for example <see cref="BuildOutcome.EmitFailed"/> when only linking failed).</summary>
    public BuildOutcome FailureOutcome { get; init; } = BuildOutcome.CompilationFailed;
}

public enum LanguageWorkerBuildOutcome
{
    Succeeded,
    Failed,
    Cancelled,
    TimedOut,
    Overloaded,
    OutOfMemory,
    Crashed
}

/// <summary>Records one build; the default records nothing.</summary>
public interface ILanguageWorkerBuildTelemetry
{
    void RecordBuild(string languageId, string toolchainId, TimeSpan duration, LanguageWorkerBuildOutcome outcome);
}

public sealed class NoLanguageWorkerBuildTelemetry : ILanguageWorkerBuildTelemetry
{
    public static NoLanguageWorkerBuildTelemetry Instance { get; } = new();

    public void RecordBuild(string languageId, string toolchainId, TimeSpan duration, LanguageWorkerBuildOutcome outcome) { }
}

/// <summary>Artifact and Compile Check builds for an <see cref="ICompilerToolchain"/>.</summary>
public sealed class CompilerBuildService(ICompilerToolchain toolchain, CompilerWorkerIdentity identity, LanguageWorkerCapabilityManifest manifest, ILanguageWorkerBuildTelemetry telemetry) : ILanguageWorkerBuildService
{
    public async Task<LanguageWorkerBuildExecution> BuildAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var stopwatch = Stopwatch.StartNew();
        var outcome = LanguageWorkerBuildOutcome.Failed;
        try
        {
            var remaining = request.DeadlineUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new OperationCanceledException("The build deadline has elapsed.", cancellationToken);
            var maximum = TimeSpan.FromMilliseconds(manifest.Limits.MaximumBuildMilliseconds);
            using var deadline = new CancellationTokenSource(remaining < maximum ? remaining : maximum);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            {
                var execution = await BuildCoreAsync(request, linked.Token).ConfigureAwait(false);
                outcome = execution.Result is BuildResult { Outcome: not BuildOutcome.Succeeded } or CompilationCheckResult { CompilationSucceeded: false } ? LanguageWorkerBuildOutcome.Failed : LanguageWorkerBuildOutcome.Succeeded;
                return execution;
            }
            // The build deadline or the compiler's own timeout, not the caller.
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                outcome = LanguageWorkerBuildOutcome.TimedOut;
                throw;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = LanguageWorkerBuildOutcome.Cancelled;
            throw;
        }
        catch (LanguageWorkerRequestException exception) when (exception.Code is "compiler-memory-limit")
        {
            outcome = LanguageWorkerBuildOutcome.OutOfMemory;
            throw;
        }
        catch (LanguageWorkerRequestException exception) when (exception.StatusCode == StatusCodes.Status429TooManyRequests)
        {
            outcome = LanguageWorkerBuildOutcome.Overloaded;
            throw;
        }
        catch (LanguageWorkerRequestException exception) when (exception.StatusCode == StatusCodes.Status503ServiceUnavailable)
        {
            outcome = LanguageWorkerBuildOutcome.Crashed;
            throw;
        }
        finally
        {
            telemetry.RecordBuild(request.Workspace.LanguageId, request.ToolchainId, stopwatch.Elapsed, outcome);
        }
    }

    private async Task<LanguageWorkerBuildExecution> BuildCoreAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        if (request.Target is not (BuildTarget.Artifact or BuildTarget.CompileCheck))
            throw new LanguageWorkerRequestException("unsupported-target", $"{toolchain.WorkspacePolicy.DisplayName} supports Artifact and Compile Check builds.");
        var workspace = WorkspaceValidator.Validate(request, toolchain.WorkspacePolicy, identity.CompilerFor(request.ToolchainId).Version);
        var buildIdentity = identity.CreateBuildIdentity(request);
        var compiled = await toolchain.CompileAsync(new CompileContext(request, workspace, buildIdentity), cancellationToken).ConfigureAwait(false);
        var (revision, selectionRevision) = (workspace.Snapshot.Revision, workspace.Snapshot.SelectionRevision);
        if (request.Target == BuildTarget.CompileCheck)
            return new LanguageWorkerBuildExecution(new CompilationCheckResult(compiled.Succeeded, compiled.Diagnostics, buildIdentity, revision, selectionRevision));
        if (!compiled.Succeeded)
            return new LanguageWorkerBuildExecution(new BuildResult(compiled.FailureOutcome, null, compiled.Diagnostics, buildIdentity, revision, selectionRevision));

        var artifact = compiled.Artifact ?? throw new InvalidOperationException("A successful compilation must return its artifact.");
        var envelope = LanguageArtifactBuilder.CreateGenericEnvelope(artifact, buildIdentity, manifest.Limits.MaximumArtifactBytes);
        return new LanguageWorkerBuildExecution(new BuildResult(BuildOutcome.Succeeded, envelope.ArtifactRef, compiled.Diagnostics, buildIdentity, revision, selectionRevision), envelope);
    }
}

public static class CompilerWorkerServiceCollectionExtensions
{
    /// <summary>Registers a compiler worker: the toolchain, its identity, the SDK build service and the language worker endpoints' services.</summary>
    public static IServiceCollection AddSharpLabNextCompilerWorker<TToolchain>(this IServiceCollection services, ServiceIdentity descriptor, LanguageWorkerCapabilityManifest manifest, LanguageWorkerHostMetadata hostMetadata, CompilerWorkerIdentity identity)
        where TToolchain : class, ICompilerToolchain
    {
        services.AddSingleton(identity);
        services.AddSingleton<ICompilerToolchain, TToolchain>();
        services.TryAddSingleton<ILanguageWorkerBuildTelemetry, NoLanguageWorkerBuildTelemetry>();
        return services.AddSharpLabNextLanguageWorker<CompilerBuildService>(descriptor, manifest, hostMetadata);
    }
}
