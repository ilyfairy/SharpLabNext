using System.Net;
using System.Text.Json;

namespace SharpLabNext.WorkerHost;

public sealed class CompilerSandboxProcessRunner : ICompilerProcessRunner, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly CompilerProcessIsolationOptions _options;
    private readonly string _sandboxId;
    private readonly string _childArgument;
    private readonly SemaphoreSlim _slots;

    public CompilerSandboxProcessRunner(HttpClient httpClient, CompilerProcessIsolationOptions options, string sandboxId, string childArgument)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxId);
        ArgumentException.ThrowIfNullOrWhiteSpace(childArgument);
        if (httpClient.BaseAddress is null || httpClient.BaseAddress.Scheme is not ("http" or "https"))
            throw new ArgumentException("The compiler sandbox client requires an absolute HTTP base address.", nameof(httpClient));
        options.Validate();
        if (!options.Enabled)
            throw new InvalidOperationException("Compiler sandbox execution cannot be disabled.");
        _httpClient = httpClient;
        _options = options;
        _sandboxId = sandboxId;
        _childArgument = childArgument;
        _slots = new SemaphoreSlim(options.MaximumConcurrentProcesses, options.MaximumConcurrentProcesses);
    }

    public async Task<TResponse> RunAsync<TRequest, TResponse>(string childArgument, TRequest request, TimeSpan timeout, CancellationToken cancellationToken) where TRequest : class where TResponse : class
    {
        if (!string.Equals(childArgument, _childArgument, StringComparison.Ordinal))
            throw new CompilerProcessProtocolException("The compiler sandbox child argument is not registered.");
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero)
            throw new CompilerProcessTimeoutException("The compiler sandbox deadline elapsed.");
        if (!await _slots.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new CompilerProcessCapacityExceededException();
        try { return await RunCoreAsync<TRequest, TResponse>(request, timeout, cancellationToken).ConfigureAwait(false); }
        finally { _slots.Release(); }
    }

    public void Dispose()
    {
        _slots.Dispose();
        _httpClient.Dispose();
    }

    private async Task<TResponse> RunCoreAsync<TRequest, TResponse>(TRequest request, TimeSpan timeout, CancellationToken cancellationToken) where TRequest : class where TResponse : class
    {
        var requestBytes = CompilerChildProtocol.SerializeRequest(request);
        if (requestBytes.Length > _options.MaximumRequestBytes)
            throw new CompilerProcessProtocolException("The compiler sandbox request exceeded its configured byte limit.");
        using var deadline = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"internal/v1/compiler-sandboxes/{Uri.EscapeDataString(_sandboxId)}/execute") { Content = new ByteArrayContent(requestBytes) };
        message.Content.Headers.ContentType = new("application/vnd.sharplabnext.compiler-child+json");
        HttpResponseMessage response;
        try { response = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new CompilerProcessTimeoutException("The compiler sandbox deadline elapsed."); }
        catch (Exception exception) when (exception is HttpRequestException or IOException) { throw new CompilerProcessCrashedException(null, "The compiler sandbox is unavailable.", exception); }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw await CreateFailureAsync(response, linked.Token).ConfigureAwait(false);
            var responseBytes = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false), _options.MaximumResponseBytes, linked.Token).ConfigureAwait(false);
            CompilerChildResponse<TResponse> envelope;
            try { envelope = CompilerChildProtocol.DeserializeResponse<TResponse>(responseBytes); }
            catch (Exception exception) when (exception is JsonException or InvalidDataException) { throw new CompilerProcessProtocolException("The compiler sandbox returned an invalid response.", exception); }
            if (envelope.Failure is { } failure)
                throw new CompilerChildReportedException(failure.Kind, failure.PublicMessage, failure.Code, failure.StatusCode);
            return envelope.Result ?? throw new CompilerProcessProtocolException("The compiler sandbox returned an empty response.");
        }
    }

    private async Task<CompilerProcessException> CreateFailureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        CompilerSandboxFailure? failure = null;
        try
        {
            var bytes = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), Math.Min(_options.MaximumStandardErrorBytes, 64 * 1024), cancellationToken).ConfigureAwait(false);
            failure = JsonSerializer.Deserialize<CompilerSandboxFailure>(bytes, JsonOptions);
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or CompilerProcessProtocolException) { }
        var message = string.IsNullOrWhiteSpace(failure?.Message) ? "The compiler sandbox request failed." : failure.Message;
        return (response.StatusCode, failure?.Error) switch
        {
            (HttpStatusCode.TooManyRequests, _) => new CompilerProcessCapacityExceededException(),
            (HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout, _) => new CompilerProcessTimeoutException(message),
            (HttpStatusCode.InsufficientStorage, _) => new CompilerProcessMemoryLimitExceededException(_options.MaximumWorkingSetBytes, _options.MaximumWorkingSetBytes),
            (HttpStatusCode.RequestEntityTooLarge, _) => new CompilerProcessProtocolException(message),
            _ => new CompilerProcessCrashedException(null, message)
        };
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximumBytes, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return output.ToArray();
            if (output.Length + read > maximumBytes)
                throw new CompilerProcessProtocolException("The compiler sandbox response exceeded its configured byte limit.");
            output.Write(buffer, 0, read);
        }
    }

    private sealed record CompilerSandboxFailure(string? Error, string? Message);
}
