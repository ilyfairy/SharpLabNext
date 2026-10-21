using SharpLabNext.ArtifactStore.Client;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.FSharp;

/// <summary>
/// F# builds behind the SDK Build endpoint. Compilation runs in the isolated child process; the worker publishes its own
/// artifact to the ArtifactStore, or returns it as a development envelope when <c>Worker:DevelopmentArtifactEnvelope:Enabled</c> is set.
/// </summary>
public sealed class FSharpLanguageWorkerBuildService(IFSharpBuildExecutor buildService, FSharpArtifactPublisher publisher, FSharpDevelopmentArtifactEnvelopeOptions envelopeOptions, ILogger<FSharpLanguageWorkerBuildService> logger) : ILanguageWorkerBuildService
{
    public async Task<LanguageWorkerBuildExecution> BuildAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var execution = await buildService.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
            if (execution.Artifact is not { } artifact)
                return new LanguageWorkerBuildExecution(execution.Result);
            if (envelopeOptions.Enabled)
                return new LanguageWorkerBuildExecution(execution.Result, FSharpDevelopmentArtifactEnvelope.FromArtifact(artifact, envelopeOptions));

            var published = await PublishAsync(request, artifact, cancellationToken).ConfigureAwait(false);
            if (execution.Result is not BuildResult { ArtifactRef: { } resultRef } || resultRef != published)
                throw new InvalidOperationException("The published F# artifact identity does not match the build result.");
            return new LanguageWorkerBuildExecution(execution.Result);
        }
        catch (FSharpBuildRequestValidationException exception)
        {
            throw new LanguageWorkerRequestException("invalid-argument", exception.Message, StatusCodes.Status400BadRequest, exception);
        }
        catch (FSharpReferenceSetUnavailableException exception)
        {
            throw new LanguageWorkerRequestException("unavailable", exception.Message, StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (FSharpBuildOutputLimitExceededException exception)
        {
            throw new LanguageWorkerRequestException("resource-exhausted", exception.Message, StatusCodes.Status413PayloadTooLarge, exception);
        }
        catch (FSharpDevelopmentArtifactEnvelopeException exception)
        {
            throw new LanguageWorkerRequestException("artifact-store-unavailable", exception.Message, StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (ArtifactBundlePublicationException exception)
        {
            throw exception.Failure switch
            {
                ArtifactBundlePublicationFailure.ResourceExhausted => new LanguageWorkerRequestException("resource-exhausted", exception.Message, StatusCodes.Status413PayloadTooLarge, exception),
                ArtifactBundlePublicationFailure.Unavailable => new LanguageWorkerRequestException("artifact-store-unavailable", exception.Message, StatusCodes.Status503ServiceUnavailable, exception),
                _ => new LanguageWorkerRequestException("artifact-store-rejected-artifact", exception.Message, StatusCodes.Status502BadGateway, exception)
            };
        }
        catch (FSharpBuildDeadlineExceededException exception)
        {
            throw new LanguageWorkerRequestException("deadline-exceeded", exception.Message, StatusCodes.Status408RequestTimeout, exception);
        }
        catch (Exception exception) when (exception is CompilerProcessCapacityExceededException or CompilerProcessMemoryLimitExceededException)
        {
            throw new LanguageWorkerRequestException("resource-exhausted", exception.Message, StatusCodes.Status429TooManyRequests, exception);
        }
        catch (CompilerProcessException exception)
        {
            FSharpWorkerLog.BuildFailed(logger, exception, request.RequestId);
            throw new LanguageWorkerRequestException("compiler-process-unavailable", "The isolated F# compiler process failed.", StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or LanguageWorkerRequestException))
        {
            FSharpWorkerLog.BuildFailed(logger, exception, request.RequestId);
            throw new LanguageWorkerRequestException("internal", "The F# worker failed to process the build.", StatusCodes.Status500InternalServerError, exception);
        }
    }

    private async Task<ArtifactRef> PublishAsync(BuildRequest request, FSharpCompiledArtifact artifact, CancellationToken cancellationToken)
    {
        var remaining = request.DeadlineUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new FSharpBuildDeadlineExceededException("The build deadline elapsed before artifact publication.", cancellationToken);
        using var deadline = new CancellationTokenSource(remaining);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await publisher.PublishAsync(artifact, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new FSharpBuildDeadlineExceededException("The build deadline elapsed while publishing the artifact.", deadline.Token);
        }
    }
}

/// <summary>F# language sessions behind the SDK session endpoints, served by the in-process F# language service.</summary>
public sealed class FSharpLanguageWorkerSessionService(FSharpLanguageSessionManager sessions, FSharpLspLimits limits) : ILanguageWorkerSessionService
{
    public async Task<LanguageSession> OpenAsync(OpenLanguageSessionRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await sessions.OpenAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FSharpBuildRequestValidationException or FSharpLspInvalidParamsException)
        {
            throw new LanguageWorkerRequestException("invalid-argument", exception.Message, StatusCodes.Status400BadRequest, exception);
        }
        catch (FSharpLspLimitExceededException exception)
        {
            throw new LanguageWorkerRequestException("resource-exhausted", exception.Message, StatusCodes.Status429TooManyRequests, exception);
        }
        catch (FSharpReferenceSetUnavailableException exception)
        {
            throw new LanguageWorkerRequestException("unavailable", exception.Message, StatusCodes.Status503ServiceUnavailable, exception);
        }
    }

    public Task<bool> CloseAsync(string sessionId, CancellationToken cancellationToken) => sessions.CloseAsync(sessionId);

    public async Task RunAsync(string sessionId, System.Net.WebSockets.WebSocket socket, CancellationToken cancellationToken)
    {
        if (!sessions.TryGet(sessionId, out var session) || session is null)
            throw new LanguageWorkerRequestException("not-found", "The F# language session does not exist.", StatusCodes.Status404NotFound);
        await using var connection = new FSharpLspJsonRpcConnection(socket, session, limits, cancellationToken);
        try
        {
            await connection.RunAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (FSharpLspSessionUnavailableException exception)
        {
            throw new LanguageWorkerRequestException("unavailable", "F# language session unavailable.", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }
}
