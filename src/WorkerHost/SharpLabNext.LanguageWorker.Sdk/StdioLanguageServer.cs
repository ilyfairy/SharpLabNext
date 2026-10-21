using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharpLabNext.Contracts;

namespace SharpLabNext.LanguageWorker.Sdk;

/// <summary>
/// A language server that speaks LSP over standard input and output (<c>Content-Length</c> framing). The SDK owns the sessions,
/// the private session directory with the workspace files, the WebSocket bridge and the process limits.
/// </summary>
public interface IStdioLanguageServer
{
    /// <summary>The language name used in messages.</summary>
    string DisplayName { get; }

    /// <summary>The server identity reported for a session (for example <c>version@commit</c>).</summary>
    string ServerVersion(string toolchainId);

    /// <summary>Rejects a session the server cannot honour; the endpoint has already checked the toolchain, language and workspace.</summary>
    void ValidateSession(OpenLanguageSessionRequest request);

    /// <summary>The server process for a session, started in <paramref name="sessionRoot"/> (which holds the workspace files).</summary>
    ProcessStartInfo CreateProcess(string toolchainId, string sessionRoot);
}

/// <summary>
/// Where sessions run, their process limits, lifetime and number (<c>Worker:WorkRoot</c>, process limits, <c>Worker:SessionTtlMinutes</c>,
/// <c>Worker:MaximumSessions</c>).
/// </summary>
public sealed record LanguageServerSettings(string WorkRoot, CompilerProcessLimits Limits, TimeSpan SessionTtl, int MaximumSessions = 64)
{
    public static LanguageServerSettings FromConfiguration(IConfiguration configuration, string defaultWorkRootName, CompilerProcessLimits? defaultLimits = null)
    {
        var compiler = ExternalCompilerSettings.FromConfiguration(configuration, defaultWorkRootName, defaultLimits);
        var section = WorkerConfiguration.Section(configuration);
        var ttlMinutes = WorkerConfiguration.BoundedInt(section["SessionTtlMinutes"], 15, 1, 24 * 60, "Worker:SessionTtlMinutes");
        var maximumSessions = WorkerConfiguration.BoundedInt(section["MaximumSessions"], 64, 1, 4096, "Worker:MaximumSessions");
        return new LanguageServerSettings(compiler.WorkRoot, compiler.Limits, TimeSpan.FromMinutes(ttlMinutes), maximumSessions);
    }
}

public static class StdioLanguageServerServiceCollectionExtensions
{
    public static IServiceCollection AddSharpLabNextStdioLanguageServer<TServer>(this IServiceCollection services, LanguageServerSettings settings)
        where TServer : class, IStdioLanguageServer
    {
        services.AddSingleton(settings);
        services.AddSingleton<IStdioLanguageServer, TServer>();
        return services.AddSingleton<ILanguageWorkerSessionService, StdioLanguageServerSessionService>();
    }
}

/// <summary>Language sessions backed by one <see cref="IStdioLanguageServer"/> process per connection.</summary>
public sealed class StdioLanguageServerSessionService(IStdioLanguageServer server, LanguageServerSettings settings, LanguageWorkerCapabilityManifest manifest, ILoggerFactory loggerFactory) : ILanguageWorkerSessionService
{
    private readonly ConcurrentDictionary<string, StdioLanguageSession> _sessions = new(StringComparer.Ordinal);
    private readonly object _openGate = new();

    public Task<LanguageSession> OpenAsync(OpenLanguageSessionRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        server.ValidateSession(request);
        foreach (var file in request.Workspace.Files)
            _ = WorkspaceValidator.NormalizeRelativePath(file.Path, server.DisplayName);
        var sessionId = $"{manifest.LanguageId}_{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var session = new LanguageSession(sessionId, manifest.LanguageId, request.ToolchainId, server.ServerVersion(request.ToolchainId), ContractSchemaVersions.Lsp, request.Workspace.Revision, request.Workspace.SelectionRevision, now.Add(settings.SessionTtl));
        lock (_openGate)
        {
            foreach (var (id, expired) in _sessions.Where(pair => pair.Value.Session.ExpiresAtUtc <= now).ToList())
            {
                if (_sessions.TryRemove(id, out _))
                    expired.Dispose();
            }
            if (_sessions.Count >= settings.MaximumSessions)
                throw new LanguageWorkerRequestException("session-capacity-exhausted", $"Too many {server.DisplayName} language sessions are open.", StatusCodes.Status429TooManyRequests);
            if (!_sessions.TryAdd(sessionId, new StdioLanguageSession(session, request.Workspace, settings.SessionTtl)))
                throw new InvalidOperationException($"A unique {server.DisplayName} language session ID could not be allocated.");
        }
        return Task.FromResult(session);
    }

    public Task<bool> CloseAsync(string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_sessions.TryRemove(sessionId, out var state))
            return Task.FromResult(false);
        state.Dispose();
        return Task.FromResult(true);
    }

    public async Task RunAsync(string sessionId, WebSocket socket, CancellationToken cancellationToken)
    {
        if (!_sessions.TryGetValue(sessionId, out var state) || state.Session.ExpiresAtUtc <= DateTimeOffset.UtcNow)
        {
            if (state is not null && _sessions.TryRemove(sessionId, out var expired))
                expired.Dispose();
            throw new LanguageWorkerRequestException("session-not-found", $"The {server.DisplayName} language session does not exist or has expired.", StatusCodes.Status404NotFound);
        }
        if (!state.TryAttach())
            throw new LanguageWorkerRequestException("session-in-use", $"The {server.DisplayName} language session already has an LSP connection.", StatusCodes.Status409Conflict);

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, state.CancellationToken);
            var bridge = new StdioLanguageServerBridge(server, settings, manifest.Limits.MaximumLspMessageBytes, loggerFactory.CreateLogger<StdioLanguageServerBridge>());
            await bridge.RunAsync(socket, state, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            state.Detach();
        }
    }
}

/// <summary>
/// One session: it ends on close and when its lifetime elapses, which also stops a connected language server. The source is only
/// cancelled, never disposed, so a connection racing a close sees a cancelled token instead of a disposed one.
/// </summary>
internal sealed class StdioLanguageSession : IDisposable
{
    private readonly CancellationTokenSource _closed;
    private int _attached;

    public StdioLanguageSession(LanguageSession session, WorkspaceSnapshot workspace, TimeSpan lifetime)
    {
        Session = session;
        Workspace = workspace;
        _closed = new CancellationTokenSource(lifetime);
        CancellationToken = _closed.Token;
    }

    public LanguageSession Session { get; }

    public WorkspaceSnapshot Workspace { get; }

    public CancellationToken CancellationToken { get; }

    public bool TryAttach() => Interlocked.CompareExchange(ref _attached, 1, 0) == 0;

    public void Detach() => Volatile.Write(ref _attached, 0);

    public void Dispose() => _closed.Cancel();
}

/// <summary>Bridges one WebSocket (one LSP message per text frame) to a language server process (<c>Content-Length</c> framing).</summary>
internal sealed partial class StdioLanguageServerBridge(IStdioLanguageServer server, LanguageServerSettings settings, int maximumMessageBytes, ILogger<StdioLanguageServerBridge> logger)
{
    private const int MaximumHeaderBytes = 8192;

    public async Task RunAsync(WebSocket socket, StdioLanguageSession session, CancellationToken cancellationToken)
    {
        var name = server.DisplayName;
        var sessionRoot = Path.Combine(settings.WorkRoot, $"lsp-{session.Session.SessionId}");
        Directory.CreateDirectory(sessionRoot);
        Process process;
        try
        {
            await WriteInitialFilesAsync(sessionRoot, session.Workspace, cancellationToken).ConfigureAwait(false);
            process = new Process { StartInfo = server.CreateProcess(session.Session.ToolchainId, sessionRoot) };
            if (!process.Start())
                throw new InvalidOperationException("Process.Start returned false.");
            LspProcessStarted(logger, name, sessionRoot, process.Id);
        }
        catch (Exception exception) when (exception is not (LanguageWorkerRequestException or OperationCanceledException))
        {
            DeleteSessionRoot(sessionRoot);
            throw new LanguageWorkerRequestException("language-server-unavailable", $"The {name} language server could not be started.", StatusCodes.Status503ServiceUnavailable, exception);
        }
        catch
        {
            DeleteSessionRoot(sessionRoot);
            throw;
        }

        using (process)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var stderrTask = CaptureStandardErrorAsync(process.StandardError.BaseStream);
            var clientToServer = PumpClientToServerAsync(socket, process.StandardInput.BaseStream, linked.Token);
            var serverToClient = PumpServerToClientAsync(process.StandardOutput.BaseStream, socket, linked.Token);
            var processTask = MonitorProcessAsync(process, linked.Token);
            try
            {
                var completed = await Task.WhenAny(clientToServer, serverToClient, processTask).ConfigureAwait(false);
                await completed.ConfigureAwait(false);
                if (completed == processTask && process.ExitCode != 0 && !cancellationToken.IsCancellationRequested)
                {
                    // stderr can hold host paths and stack traces: it goes to the log, not to the client.
                    LanguageServerCrashed(logger, name, process.ExitCode, PublicText(await stderrTask.ConfigureAwait(false)));
                    throw new LanguageWorkerRequestException("language-server-crashed", $"The {name} language server exited unexpectedly.", StatusCodes.Status503ServiceUnavailable);
                }
            }
            finally
            {
                await linked.CancelAsync().ConfigureAwait(false);
                Kill(process);
                await Task.WhenAll(clientToServer, serverToClient, processTask, stderrTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, $"{name} language server connection closed.", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (WebSocketException) { }
                }
                DeleteSessionRoot(sessionRoot);
            }
        }
    }

    private async Task PumpClientToServerAsync(WebSocket socket, Stream serverInput, CancellationToken cancellationToken)
    {
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            var payload = await ReceiveWebSocketMessageAsync(socket, cancellationToken).ConfigureAwait(false);
            if (payload is null)
                break;
            var header = Encoding.ASCII.GetBytes($"Content-Length: {payload.Length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");
            await serverInput.WriteAsync(header, cancellationToken).ConfigureAwait(false);
            await serverInput.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
            await serverInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PumpServerToClientAsync(Stream serverOutput, WebSocket socket, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var payload = await ReadLspMessageAsync(serverOutput, cancellationToken).ConfigureAwait(false);
            if (payload is null || socket.State != WebSocketState.Open)
                break;
            await socket.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<byte[]?> ReceiveWebSocketMessageAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[Math.Min(16 * 1024, maximumMessageBytes)];
        using var content = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (result.MessageType != WebSocketMessageType.Text)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.InvalidMessageType, $"{server.DisplayName} LSP messages must be UTF-8 JSON text.", CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            if (content.Length + result.Count > maximumMessageBytes)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, $"{server.DisplayName} LSP message exceeds the configured limit.", CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            content.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return content.ToArray();
        }
    }

    private async Task<byte[]?> ReadLspMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var header = new MemoryStream();
        var matched = 0;
        byte[] delimiter = [13, 10, 13, 10];
        while (header.Length < MaximumHeaderBytes)
        {
            var value = await ReadByteAsync(stream, cancellationToken).ConfigureAwait(false);
            if (value < 0)
                return header.Length == 0 ? null : throw InvalidFrame("The LSP header ended unexpectedly.");
            header.WriteByte(checked((byte)value));
            matched = value == delimiter[matched] ? matched + 1 : value == delimiter[0] ? 1 : 0;
            if (matched == delimiter.Length)
                break;
        }
        if (matched != delimiter.Length)
            throw InvalidFrame("The LSP header exceeds its size limit.");

        var headerText = Encoding.ASCII.GetString(header.GetBuffer(), 0, checked((int)header.Length));
        int? contentLength = null;
        foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0)
                throw InvalidFrame("The LSP header is malformed.");
            if (!line[..separator].Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (contentLength is not null || !int.TryParse(line[(separator + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                throw InvalidFrame("The LSP Content-Length header is invalid.");
            contentLength = parsed;
        }
        if (contentLength is null or <= 0 || contentLength > maximumMessageBytes)
            throw InvalidFrame("The LSP payload exceeds the configured limit.");

        var payload = new byte[contentLength.Value];
        var offset = 0;
        while (offset < payload.Length)
        {
            var read = await stream.ReadAsync(payload.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw InvalidFrame("The LSP payload ended unexpectedly.");
            offset += read;
        }
        return payload;
    }

    private async Task<int> MonitorProcessAsync(Process process, CancellationToken cancellationToken)
    {
        var exitTask = process.WaitForExitAsync(CancellationToken.None);
        while (!exitTask.IsCompleted)
        {
            await Task.WhenAny(exitTask, Task.Delay(100, cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (exitTask.IsCompleted)
                break;
            try
            {
                process.Refresh();
                if (process.WorkingSet64 > settings.Limits.MaximumProcessWorkingSetBytes)
                {
                    Kill(process);
                    throw new LanguageWorkerRequestException("language-server-memory-limit", $"The {server.DisplayName} language server exceeded its memory limit.", StatusCodes.Status429TooManyRequests);
                }
            }
            catch (InvalidOperationException) when (process.HasExited) { }
        }
        await exitTask.ConfigureAwait(false);
        return process.ExitCode;
    }

    private async Task<string> CaptureStandardErrorAsync(Stream stream)
    {
        var maximumBytes = settings.Limits.MaximumProcessOutputBytes;
        using var result = new MemoryStream(Math.Min(maximumBytes, 16 * 1024));
        var buffer = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
                break;
            if (result.Length < maximumBytes)
                result.Write(buffer, 0, Math.Min(read, maximumBytes - checked((int)result.Length)));
        }
        return Encoding.UTF8.GetString(result.GetBuffer(), 0, checked((int)result.Length));
    }

    private async Task WriteInitialFilesAsync(string sessionRoot, WorkspaceSnapshot workspace, CancellationToken cancellationToken)
    {
        foreach (var file in workspace.Files)
        {
            var relativePath = WorkspaceValidator.NormalizeRelativePath(file.Path, server.DisplayName);
            var path = Path.Combine(sessionRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, file.Text, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<int> ReadByteAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[1];
        var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        return read == 0 ? -1 : buffer[0];
    }

    private static string PublicText(string value, int maximumCharacters = 1024)
    {
        var compact = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length <= maximumCharacters ? compact : compact[..maximumCharacters];
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
    }

    private static LanguageWorkerRequestException InvalidFrame(string message) => new("language-server-protocol-error", message, StatusCodes.Status502BadGateway);

    private void DeleteSessionRoot(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LspSessionCleanupFailed(logger, exception, path);
        }
    }

    [LoggerMessage(EventId = 6102, Level = LogLevel.Warning, Message = "Failed to remove the LSP session directory {SessionRoot}.")]
    private static partial void LspSessionCleanupFailed(ILogger logger, Exception exception, string sessionRoot);

    [LoggerMessage(EventId = 6104, Level = LogLevel.Warning, Message = "{Language} language server exited with code {ExitCode}: {StandardError}")]
    private static partial void LanguageServerCrashed(ILogger logger, string language, int exitCode, string standardError);

    [LoggerMessage(EventId = 6103, Level = LogLevel.Information, Message = "{Language} language server started in {SessionRoot} (pid {Pid}).")]
    private static partial void LspProcessStarted(ILogger logger, string language, string sessionRoot, int pid);
}
