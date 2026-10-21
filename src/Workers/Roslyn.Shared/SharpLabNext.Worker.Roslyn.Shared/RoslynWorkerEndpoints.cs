using System.Diagnostics;
using SharpLabNext.ArtifactStore.Client;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.Roslyn;

/// <summary>
/// Roslyn builds behind the SDK Build endpoint. Compilation runs in the isolated child process; the worker publishes its own
/// artifact to the ArtifactStore, or returns it as a development envelope when <c>Worker:DevelopmentArtifactEnvelope:Enabled</c> is set.
/// </summary>
public sealed class RoslynLanguageWorkerBuildService(IRoslynBuildExecutor buildService, RoslynArtifactPublisher publisher, DevelopmentArtifactEnvelopeOptions envelopeOptions, ILoggerFactory loggerFactory) : ILanguageWorkerBuildService
{
    public async Task<LanguageWorkerBuildExecution> BuildAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var execution = await buildService.ExecuteAsync(request, cancellationToken).ConfigureAwait(false);
            if (execution.Artifact is not { } artifact)
                return new LanguageWorkerBuildExecution(execution.Result);
            if (envelopeOptions.Enabled)
                return new LanguageWorkerBuildExecution(execution.Result, DevelopmentArtifactEnvelope.FromArtifact(artifact, envelopeOptions));

            var published = await PublishAsync(request, artifact, cancellationToken).ConfigureAwait(false);
            if (execution.Result is not BuildResult { ArtifactRef: { } resultRef } || resultRef != published)
                throw new InvalidOperationException("The published artifact identity does not match the build result.");
            return new LanguageWorkerBuildExecution(execution.Result);
        }
        catch (BuildRequestValidationException exception)
        {
            throw new LanguageWorkerRequestException("invalid-argument", exception.Message, StatusCodes.Status400BadRequest, exception);
        }
        catch (Exception exception) when (exception is ReferenceSetUnavailableException or CompilerIdentityMismatchException)
        {
            throw new LanguageWorkerRequestException("unavailable", exception.Message, StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (BuildOutputLimitExceededException exception)
        {
            throw new LanguageWorkerRequestException("resource-exhausted", exception.Message, StatusCodes.Status413PayloadTooLarge, exception);
        }
        catch (DevelopmentArtifactEnvelopeException exception)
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
        catch (BuildDeadlineExceededException exception)
        {
            throw new LanguageWorkerRequestException("deadline-exceeded", exception.Message, StatusCodes.Status408RequestTimeout, exception);
        }
        catch (Exception exception) when (exception is CompilerProcessCapacityExceededException or CompilerProcessMemoryLimitExceededException)
        {
            throw new LanguageWorkerRequestException("resource-exhausted", exception.Message, StatusCodes.Status429TooManyRequests, exception);
        }
        catch (CompilerProcessException exception)
        {
            LogFailure(exception, request.RequestId);
            throw new LanguageWorkerRequestException("compiler-process-unavailable", "The isolated Roslyn compiler process failed.", StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or LanguageWorkerRequestException))
        {
            LogFailure(exception, request.RequestId);
            throw new LanguageWorkerRequestException("internal", "The Roslyn worker failed to process the build.", StatusCodes.Status500InternalServerError, exception);
        }
    }

    private void LogFailure(Exception exception, string requestId) => WorkerLog.InternalBuildFailure(loggerFactory.CreateLogger("SharpLabNext.Worker.Roslyn"), exception, requestId, Activity.Current?.TraceId.ToString() ?? string.Empty);

    private async Task<ArtifactRef> PublishAsync(BuildRequest request, CompiledArtifact artifact, CancellationToken cancellationToken)
    {
        var remaining = request.DeadlineUtc - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero)
            throw new BuildDeadlineExceededException("The build deadline elapsed before artifact publication.", cancellationToken);
        using var deadline = new CancellationTokenSource(remaining);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await publisher.PublishAsync(artifact, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new BuildDeadlineExceededException("The build deadline elapsed while publishing the artifact.", deadline.Token);
        }
    }
}

/// <summary>C# and Visual Basic language sessions behind the SDK session endpoints, served by the in-process Roslyn workspace.</summary>
public sealed class RoslynLanguageWorkerSessionService(RoslynLanguageSessionManager sessions, LspLimits limits) : ILanguageWorkerSessionService
{
    public async Task<LanguageSession> OpenAsync(OpenLanguageSessionRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await sessions.OpenAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is BuildRequestValidationException or LspInvalidParamsException)
        {
            throw new LanguageWorkerRequestException("invalid-argument", exception.Message, StatusCodes.Status400BadRequest, exception);
        }
        catch (LspLimitExceededException exception)
        {
            throw new LanguageWorkerRequestException("resource-exhausted", exception.Message, StatusCodes.Status429TooManyRequests, exception);
        }
        catch (Exception exception) when (exception is ReferenceSetUnavailableException or CompilerIdentityMismatchException)
        {
            throw new LanguageWorkerRequestException("unavailable", exception.Message, StatusCodes.Status503ServiceUnavailable, exception);
        }
    }

    public Task<bool> CloseAsync(string sessionId, CancellationToken cancellationToken) => sessions.CloseAsync(sessionId);

    public async Task RunAsync(string sessionId, System.Net.WebSockets.WebSocket socket, CancellationToken cancellationToken)
    {
        if (!sessions.TryGet(sessionId, out var session) || session is null)
            throw new LanguageWorkerRequestException("not-found", "The language session does not exist.", StatusCodes.Status404NotFound);
        await using var connection = new LspJsonRpcWebSocketConnection(socket, session, limits, cancellationToken);
        try
        {
            await connection.RunAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (LspSessionUnavailableException exception)
        {
            throw new LanguageWorkerRequestException("unavailable", "Language session unavailable.", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }
}
