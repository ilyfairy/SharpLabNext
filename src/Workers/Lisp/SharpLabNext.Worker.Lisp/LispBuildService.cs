using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Observability;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.Lisp;

public sealed class LispBuildService(LispReferenceSetProvider referenceSets, ICompilerProcessRunner processRunner, LispWorkerSettings settings, LanguageWorkerCapabilityManifest manifest) : ILanguageWorkerBuildService
{
    public async Task<LanguageWorkerBuildExecution> BuildAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var telemetryOutcome = SharpLabNextTelemetryOutcome.Failed;
        try
        {
            var remaining = request.DeadlineUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new OperationCanceledException("The Lisp compiler deadline has elapsed.", cancellationToken);
            var maximum = TimeSpan.FromMilliseconds(manifest.Limits.MaximumBuildMilliseconds);
            using var deadline = new CancellationTokenSource(remaining < maximum ? remaining : maximum);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            {
                var execution = await BuildCoreAsync(request, linked.Token).ConfigureAwait(false);
                telemetryOutcome = OutcomeFor(execution.Result);
                return execution;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                telemetryOutcome = SharpLabNextTelemetryOutcome.TimedOut;
                throw;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.Cancelled;
            throw;
        }
        catch (CompilerProcessCapacityExceededException exception)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.Overloaded;
            throw RequestException("compiler-capacity-exhausted", "DotCL compiler sandbox capacity is exhausted.", StatusCodes.Status429TooManyRequests, exception);
        }
        catch (CompilerProcessMemoryLimitExceededException exception)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.OutOfMemory;
            throw RequestException("compiler-memory-limit", "The DotCL compiler sandbox exceeded its memory limit.", StatusCodes.Status429TooManyRequests, exception);
        }
        catch (CompilerProcessTimeoutException exception)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.TimedOut;
            throw new OperationCanceledException("The DotCL compiler sandbox deadline elapsed.", exception, cancellationToken);
        }
        catch (CompilerChildReportedException exception)
        {
            throw MapFailure(exception, cancellationToken);
        }
        catch (CompilerProcessProtocolException exception)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.Crashed;
            throw RequestException("compiler-sandbox-protocol-error", "The isolated DotCL compiler returned an invalid response.", StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (CompilerProcessException exception)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.Crashed;
            throw RequestException("compiler-sandbox-unavailable", "The isolated DotCL compiler sandbox failed.", StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (LispBuildRequestValidationException exception)
        {
            throw RequestException("invalid-workspace", exception.Message, StatusCodes.Status400BadRequest, exception);
        }
        catch (LispReferenceSetUnavailableException exception)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.Crashed;
            throw RequestException("unsupported-reference-set", exception.Message, StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (LispBuildOutputLimitExceededException exception)
        {
            throw RequestException("artifact-too-large", "The compiler output exceeds the configured artifact limit.", StatusCodes.Status413PayloadTooLarge, exception);
        }
        catch (LispCompilerFailureException exception)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.Crashed;
            throw RequestException("compiler-failure", "The DotCL compiler runtime is unavailable.", StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (LanguageWorkerRequestException exception) when (exception.StatusCode == StatusCodes.Status429TooManyRequests)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.Overloaded;
            throw;
        }
        catch (LanguageWorkerRequestException exception) when (exception.StatusCode == StatusCodes.Status503ServiceUnavailable)
        {
            telemetryOutcome = SharpLabNextTelemetryOutcome.Crashed;
            throw;
        }
        finally
        {
            stopwatch.Stop();
            SharpLabNextTelemetry.Metrics.RecordBuild(LispToolchain.LanguageId, request.ToolchainId, stopwatch.Elapsed, telemetryOutcome, cacheHit: false);
        }
    }

    private async Task<LanguageWorkerBuildExecution> BuildCoreAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        var workspace = LispWorkspaceValidator.Validate(request, manifest);
        var referenceSet = referenceSets.Get(request.ReferenceSetId);
        var response = await CompileAsync(request, cancellationToken).ConfigureAwait(false);
        ValidateResponse(request, response, workspace.Snapshot);
        var identity = settings.Identity.CreateBuildIdentity(referenceSet.Definition.Id);
        if (request.Target == BuildTarget.CompileCheck)
            return new LanguageWorkerBuildExecution(new CompilationCheckResult(response.CompilationSucceeded, response.Diagnostics, identity, workspace.Snapshot.Revision, workspace.Snapshot.SelectionRevision));
        if (!response.CompilationSucceeded)
            return new LanguageWorkerBuildExecution(new BuildResult(BuildOutcome.CompilationFailed, null, response.Diagnostics, identity, workspace.Snapshot.Revision, workspace.Snapshot.SelectionRevision));
        if (!response.EmitSucceeded)
            return new LanguageWorkerBuildExecution(new BuildResult(BuildOutcome.EmitFailed, null, response.Diagnostics, identity, workspace.Snapshot.Revision, workspace.Snapshot.SelectionRevision));

        var sourceOrder = string.Join('\n', workspace.OrderedFiles.Select(static file => file.Path));
        var files = new List<LanguageArtifactFile>
        {
            new(ArtifactFileRoles.PrimaryAssembly, LispToolchain.EntryAssembly, ReadAsset(LispToolchain.EntryAssembly)),
            new(ArtifactFileRoles.RuntimeAsset, LispToolchain.RuntimeSupportAssemblyName, ReadAsset(LispToolchain.RuntimeSupportAssemblyName)),
            new(ArtifactFileRoles.RuntimeAsset, LispToolchain.RuntimeDependenciesName, ReadAsset(LispToolchain.RuntimeDependenciesName)),
            new(ArtifactFileRoles.RuntimeAsset, LispToolchain.RuntimeConfigName, ReadAsset(LispToolchain.RuntimeConfigName)),
            new(ArtifactFileRoles.RuntimeAsset, LispToolchain.CoreName, ReadAsset(LispToolchain.CoreName)),
            new(ArtifactFileRoles.RuntimeAsset, $"{LispToolchain.WindowsArtifactDirectory}/{LispToolchain.EntryAssembly}", ReadAsset(LispToolchain.WindowsRuntimeDirectory, LispToolchain.EntryAssembly)),
            new(ArtifactFileRoles.RuntimeAsset, $"{LispToolchain.WindowsArtifactDirectory}/{LispToolchain.RuntimeDependenciesName}", ReadAsset(LispToolchain.WindowsRuntimeDirectory, LispToolchain.RuntimeDependenciesName)),
            new(ArtifactFileRoles.RuntimeAsset, $"{LispToolchain.WindowsArtifactDirectory}/{LispToolchain.RuntimeConfigName}", ReadAsset(LispToolchain.WindowsRuntimeDirectory, LispToolchain.RuntimeConfigName)),
            new(ArtifactFileRoles.RuntimeAsset, $"{LispToolchain.WindowsArtifactDirectory}/{LispToolchain.RuntimeSupportAssemblyName}", ReadAsset(LispToolchain.WindowsRuntimeDirectory, LispToolchain.RuntimeSupportAssemblyName)),
            new(ArtifactFileRoles.RuntimeAsset, $"{LispToolchain.WindowsArtifactDirectory}/{LispToolchain.CoreName}", ReadAsset(LispToolchain.WindowsRuntimeDirectory, LispToolchain.CoreName)),
            new(ArtifactFileRoles.License, LispToolchain.LicenseName, ReadAsset(LispToolchain.LicenseName)),
            new(ArtifactFileRoles.ProcessorAssembly, LispToolchain.UserFaslName, response.Fasl)
        };
        var definition = new LanguageArtifactDefinition(
            LispToolchain.ArtifactFormat,
            "Common Lisp",
            referenceSet.Definition.Id,
            referenceSet.Definition.TargetFramework,
            new ArtifactRuntimeRequirement("coreclr", [new FrameworkRequirement("Microsoft.NETCore.App", referenceSet.Definition.FrameworkVersion)], "x64", []),
            [LispToolchain.MetadataFeatureTag],
            BuildOutputKind.Console,
            LispToolchain.EntryAssembly,
            "DotCL.Program::Main",
            files,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["compiler"] = "DotCL",
                ["compilerVersion"] = settings.Identity.CompilerVersion,
                ["compilerCommit"] = settings.Identity.CompilerCommit,
                ["compilerSourceUri"] = LispToolchain.SourceUri,
                ["portablePdb"] = "false",
                ["dotnetInvoke"] = "supported",
                [ArtifactRuntimeLaunchers.MetadataKey] = LispToolchain.RuntimeLauncherId,
                ["offlinePolicy"] = "nuget:require, nuget:resolve, and Quicklisp are disabled",
                ["sourceOrderSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceOrder)))
            });
        var envelope = LanguageArtifactBuilder.CreateGenericEnvelope(definition, identity, manifest.Limits.MaximumArtifactBytes);
        return new LanguageWorkerBuildExecution(new BuildResult(BuildOutcome.Succeeded, envelope.ArtifactRef, response.Diagnostics, identity, workspace.Snapshot.Revision, workspace.Snapshot.SelectionRevision), envelope);
    }

    private async Task<LispCompilerResponse> CompileAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        var remaining = request.DeadlineUtc - DateTimeOffset.UtcNow;
        var maximum = TimeSpan.FromMilliseconds(manifest.Limits.MaximumBuildMilliseconds);
        var timeout = remaining < maximum ? remaining : maximum;
        if (timeout <= TimeSpan.Zero)
            throw new OperationCanceledException("The Lisp compiler deadline has elapsed.", cancellationToken);
        return await processRunner.RunAsync<BuildRequest, LispCompilerResponse>(LispCompilerChild.ChildArgument, request, timeout, cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateResponse(BuildRequest request, LispCompilerResponse response, WorkspaceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.CompilerProcessId <= 0)
            throw new CompilerProcessProtocolException("The Lisp compiler sandbox returned an invalid process identity.");
        if (request.Target == BuildTarget.Artifact && response.CompilationSucceeded && response.EmitSucceeded && response.Fasl.Length == 0)
            throw new CompilerProcessProtocolException("The Lisp compiler sandbox omitted a successful FASL.");
        if ((!response.CompilationSucceeded || !response.EmitSucceeded) && response.Fasl.Length != 0)
            throw new CompilerProcessProtocolException("The Lisp compiler sandbox returned a FASL for a failed build.");
        if (response.Diagnostics.Any(diagnostic => diagnostic.WorkspaceRevision != snapshot.Revision || diagnostic.SelectionRevision != snapshot.SelectionRevision))
            throw new CompilerProcessProtocolException("The Lisp compiler sandbox returned diagnostics for another workspace revision.");
    }

    private byte[] ReadAsset(string fileName)
        => ReadAsset(string.Empty, fileName);

    private byte[] ReadAsset(string directory, string fileName)
    {
        var path = Path.Combine(settings.DotclDirectory, directory, fileName);
        if (!File.Exists(path))
            throw new LispCompilerFailureException($"The pinned DotCL runtime asset '{fileName}' is unavailable.");
        return File.ReadAllBytes(path);
    }

    private static SharpLabNextTelemetryOutcome OutcomeFor(OperationResult result) => result switch
    {
        BuildResult { Outcome: BuildOutcome.Succeeded } => SharpLabNextTelemetryOutcome.Succeeded,
        CompilationCheckResult { CompilationSucceeded: true } => SharpLabNextTelemetryOutcome.Succeeded,
        BuildResult or CompilationCheckResult => SharpLabNextTelemetryOutcome.Failed,
        _ => SharpLabNextTelemetryOutcome.Succeeded
    };

    private static Exception MapFailure(CompilerChildReportedException exception, CancellationToken cancellationToken) => exception.Kind switch
    {
        CompilerChildFailureKind.InvalidRequest => RequestException("invalid-workspace", exception.PublicMessage, StatusCodes.Status400BadRequest, exception),
        CompilerChildFailureKind.ReferenceSetUnavailable => RequestException("unsupported-reference-set", exception.PublicMessage, StatusCodes.Status503ServiceUnavailable, exception),
        CompilerChildFailureKind.OutputLimitExceeded => RequestException("artifact-too-large", exception.PublicMessage, StatusCodes.Status413PayloadTooLarge, exception),
        CompilerChildFailureKind.DeadlineExceeded => new OperationCanceledException(exception.PublicMessage, exception, cancellationToken),
        CompilerChildFailureKind.CompilerFailure => RequestException("compiler-failure", exception.PublicMessage, StatusCodes.Status503ServiceUnavailable, exception),
        _ => RequestException("compiler-sandbox-unavailable", "The isolated DotCL compiler failed.", StatusCodes.Status503ServiceUnavailable, exception)
    };

    private static LanguageWorkerRequestException RequestException(string code, string message, int statusCode, Exception exception) => new(code, message, statusCode, exception);
}
