using SharpLabNext.ArtifactStore.Client;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.IL;

/// <summary>
/// IL builds behind the SDK Build endpoint. The worker publishes its own artifact to the ArtifactStore, or returns it as a
/// development envelope when <c>Worker:DevelopmentArtifactEnvelope:Enabled</c> is set.
/// </summary>
public sealed class IlLanguageWorkerBuildService(IlBuildService buildService, IlArtifactPublisher publisher, IlDevelopmentArtifactEnvelopeOptions envelopeOptions, ILogger<IlLanguageWorkerBuildService> logger) : ILanguageWorkerBuildService
{
    public async Task<LanguageWorkerBuildExecution> BuildAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var execution = await buildService.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
            if (execution.Artifact is not { } artifact)
                return new LanguageWorkerBuildExecution(execution.Result);
            if (envelopeOptions.Enabled)
            {
                if (artifact.PeImage.Length > envelopeOptions.MaxBytes)
                    throw new IlDevelopmentArtifactEnvelopeException($"The IL artifact exceeds the {envelopeOptions.MaxBytes} byte envelope limit.");
                return new LanguageWorkerBuildExecution(execution.Result, new LanguageWorkerArtifactEnvelope(artifact.ArtifactRef, artifact.ArtifactFormat, artifact.AssemblyName, artifact.ReferenceSetId, artifact.TargetFramework, Convert.ToBase64String(artifact.PeImage), null, artifact.Manifest, artifact.Files));
            }

            var published = await PublishAsync(request, artifact, cancellationToken).ConfigureAwait(false);
            if (execution.Result is not BuildResult { ArtifactRef: { } resultRef } || resultRef != published)
                throw new InvalidOperationException("The published IL artifact identity does not match the build result.");
            return new LanguageWorkerBuildExecution(execution.Result);
        }
        catch (IlBuildRequestValidationException exception)
        {
            throw new LanguageWorkerRequestException("invalid-argument", exception.Message, StatusCodes.Status400BadRequest, exception);
        }
        catch (IlReferenceSetUnavailableException exception)
        {
            throw new LanguageWorkerRequestException("unavailable", exception.Message, StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (IlAssemblerUnavailableException exception)
        {
            IlWorkerLog.AssemblerUnavailable(logger, exception, request.RequestId);
            throw new LanguageWorkerRequestException("unavailable", "The isolated IL assembler is unavailable.", StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (IlBuildOutputLimitExceededException exception)
        {
            throw new LanguageWorkerRequestException("resource-exhausted", exception.Message, StatusCodes.Status413PayloadTooLarge, exception);
        }
        catch (IlDevelopmentArtifactEnvelopeException exception)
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
        catch (Exception exception) when (exception is not (OperationCanceledException or LanguageWorkerRequestException))
        {
            IlWorkerLog.BuildFailed(logger, exception, request.RequestId);
            throw new LanguageWorkerRequestException("internal", "The IL worker failed to process the build.", StatusCodes.Status500InternalServerError, exception);
        }
    }

    private async Task<ArtifactRef> PublishAsync(BuildRequest request, IlCompiledArtifact artifact, CancellationToken cancellationToken)
    {
        var remaining = request.DeadlineUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new IlBuildDeadlineExceededException("The build deadline elapsed before artifact publication.", cancellationToken);
        using var deadline = new CancellationTokenSource(remaining);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await publisher.PublishAsync(artifact, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new IlBuildDeadlineExceededException("The build deadline elapsed while publishing the artifact.", deadline.Token);
        }
    }
}

/// <summary>IL language sessions behind the SDK session endpoints, served by the in-process IL language service.</summary>
public sealed class IlLanguageWorkerSessionService(IlLanguageSessionManager sessions, IlLspLimits limits) : ILanguageWorkerSessionService
{
    public async Task<LanguageSession> OpenAsync(OpenLanguageSessionRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await sessions.OpenAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IlBuildRequestValidationException or IlLspInvalidParamsException)
        {
            throw new LanguageWorkerRequestException("invalid-argument", exception.Message, StatusCodes.Status400BadRequest, exception);
        }
        catch (IlLspLimitExceededException exception)
        {
            throw new LanguageWorkerRequestException("resource-exhausted", exception.Message, StatusCodes.Status429TooManyRequests, exception);
        }
        catch (IlReferenceSetUnavailableException exception)
        {
            throw new LanguageWorkerRequestException("unavailable", exception.Message, StatusCodes.Status503ServiceUnavailable, exception);
        }
    }

    public Task<bool> CloseAsync(string sessionId, CancellationToken cancellationToken) => Task.FromResult(sessions.Close(sessionId));

    public async Task RunAsync(string sessionId, System.Net.WebSockets.WebSocket socket, CancellationToken cancellationToken)
    {
        if (!sessions.TryGet(sessionId, out var session) || session is null)
            throw new LanguageWorkerRequestException("not-found", "The IL language session does not exist.", StatusCodes.Status404NotFound);
        await using var connection = new IlLspJsonRpcConnection(socket, session, limits, cancellationToken);
        try
        {
            await connection.RunAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IlLspSessionUnavailableException exception)
        {
            throw new LanguageWorkerRequestException("unavailable", "IL language session unavailable.", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }
}
