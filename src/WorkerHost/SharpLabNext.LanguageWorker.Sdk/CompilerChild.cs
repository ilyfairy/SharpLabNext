using Microsoft.AspNetCore.Http;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.LanguageWorker.Sdk;

/// <summary>
/// How a worker names its isolated compiler child: <paramref name="DisplayName"/> in messages and <paramref name="IsolationName"/>
/// (<c>process</c> for a local child, <c>sandbox</c> for a Supervisor container) in error codes such as <c>compiler-sandbox-unavailable</c>.
/// </summary>
public sealed record CompilerChildOptions(string DisplayName, string IsolationName);

/// <summary>Runs a compilation in an isolated child (<see cref="ICompilerProcessRunner"/>) and reports its failures as worker errors.</summary>
public static class CompilerChildClient
{
    public static async Task<TResponse> RunAsync<TRequest, TResponse>(ICompilerProcessRunner runner, string childArgument, TRequest request, TimeSpan timeout, CompilerChildOptions options, CancellationToken cancellationToken)
        where TRequest : class
        where TResponse : class
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(options);
        if (timeout <= TimeSpan.Zero)
            throw new OperationCanceledException($"The {options.DisplayName} compiler deadline has elapsed.", cancellationToken);
        var (name, isolation) = (options.DisplayName, options.IsolationName);
        try
        {
            return await runner.RunAsync<TRequest, TResponse>(childArgument, request, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (CompilerProcessCapacityExceededException exception)
        {
            throw new LanguageWorkerRequestException("compiler-capacity-exhausted", $"{name} compiler {isolation} capacity is exhausted.", StatusCodes.Status429TooManyRequests, exception);
        }
        catch (CompilerProcessMemoryLimitExceededException exception)
        {
            throw new LanguageWorkerRequestException("compiler-memory-limit", $"The {name} compiler {isolation} exceeded its memory limit.", StatusCodes.Status429TooManyRequests, exception);
        }
        catch (CompilerProcessTimeoutException exception)
        {
            throw new OperationCanceledException($"The {name} compiler {isolation} deadline elapsed.", exception, cancellationToken);
        }
        catch (CompilerChildReportedException exception) when (ReportedWorkerError(exception) is { } reported)
        {
            throw reported;
        }
        catch (CompilerChildReportedException exception)
        {
            throw exception.Kind switch
            {
                CompilerChildFailureKind.InvalidRequest => new LanguageWorkerRequestException("invalid-workspace", exception.PublicMessage, StatusCodes.Status400BadRequest, exception),
                CompilerChildFailureKind.ReferenceSetUnavailable => new LanguageWorkerRequestException("unsupported-reference-set", exception.PublicMessage, StatusCodes.Status503ServiceUnavailable, exception),
                CompilerChildFailureKind.OutputLimitExceeded => new LanguageWorkerRequestException("artifact-too-large", exception.PublicMessage, StatusCodes.Status413PayloadTooLarge, exception),
                CompilerChildFailureKind.DeadlineExceeded => new OperationCanceledException(exception.PublicMessage, exception, cancellationToken),
                CompilerChildFailureKind.CompilerFailure => new LanguageWorkerRequestException("compiler-failure", exception.PublicMessage, StatusCodes.Status503ServiceUnavailable, exception),
                _ => new LanguageWorkerRequestException($"compiler-{isolation}-unavailable", $"The isolated {name} compiler failed.", StatusCodes.Status503ServiceUnavailable, exception)
            };
        }
        catch (CompilerProcessProtocolException exception)
        {
            throw new LanguageWorkerRequestException($"compiler-{isolation}-protocol-error", $"The isolated {name} compiler returned an invalid response.", StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch (CompilerProcessException exception)
        {
            throw new LanguageWorkerRequestException($"compiler-{isolation}-unavailable", $"The isolated {name} compiler {isolation} failed.", StatusCodes.Status503ServiceUnavailable, exception);
        }
    }

    // The child reports the worker error it raised, so a build fails the same way isolated or in process. A sandboxed child may
    // run user code (Lisp macros), so only a well-formed error code and an HTTP error status are taken over.
    private static LanguageWorkerRequestException? ReportedWorkerError(CompilerChildReportedException exception) =>
        exception is { Code: { Length: > 0 and <= 64 } code, StatusCode: >= 400 and <= 599 and var status } && code.All(static character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-')
            ? new LanguageWorkerRequestException(code, exception.PublicMessage, status, exception) : null;
}

/// <summary>The child side of an isolated compilation: one request in, one typed response or failure out.</summary>
public static class CompilerChildHost
{
    /// <summary>
    /// Reads the request, compiles it and writes the response. A worker error is reported with its code and status, which the
    /// parent raises again, and a kind for parents that fall back to it: 400 is an invalid request, 413 an output limit,
    /// <c>unsupported-reference-set</c> an unavailable reference set and any other error a compiler failure; cancellation is a
    /// deadline and anything else an internal failure.
    /// </summary>
    public static async Task RunAsync<TRequest, TResponse>(Stream input, Stream output, CompilerProcessIsolationOptions limits, string displayName, Func<TRequest, CancellationToken, Task<TResponse>> compile)
        where TRequest : class
        where TResponse : class
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(compile);
        try
        {
            var request = await CompilerChildProtocol.ReadRequestAsync<TRequest>(input, limits.MaximumRequestBytes, CancellationToken.None).ConfigureAwait(false);
            var response = await compile(request, CancellationToken.None).ConfigureAwait(false);
            await CompilerChildProtocol.WriteSuccessAsync(output, response, limits.MaximumResponseBytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (LanguageWorkerRequestException exception)
        {
            var kind = exception switch
            {
                { StatusCode: StatusCodes.Status400BadRequest } => CompilerChildFailureKind.InvalidRequest,
                { StatusCode: StatusCodes.Status413PayloadTooLarge } => CompilerChildFailureKind.OutputLimitExceeded,
                { Code: "unsupported-reference-set" } => CompilerChildFailureKind.ReferenceSetUnavailable,
                _ => CompilerChildFailureKind.CompilerFailure
            };
            await CompilerChildProtocol.WriteFailureAsync<TResponse>(output, kind, exception.PublicMessage, limits.MaximumResponseBytes, CancellationToken.None, exception.Code, exception.StatusCode).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await WriteFailureAsync(CompilerChildFailureKind.DeadlineExceeded, $"The {displayName} compiler process deadline elapsed.").ConfigureAwait(false);
        }
        catch (Exception)
        {
            await WriteFailureAsync(CompilerChildFailureKind.Internal, $"The {displayName} compiler process failed.").ConfigureAwait(false);
        }

        async Task WriteFailureAsync(CompilerChildFailureKind kind, string message) => await CompilerChildProtocol.WriteFailureAsync<TResponse>(output, kind, message, limits.MaximumResponseBytes, CancellationToken.None).ConfigureAwait(false);
    }
}
