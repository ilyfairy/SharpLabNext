using System.Formats.Tar;
using Microsoft.Extensions.Options;
using SharpLabNext.Contracts;

namespace SharpLabNext.RuntimeSupervisor;

public sealed class CompilerSandboxExecutor : IDisposable
{
    private readonly IDockerEngineClient _docker;
    private readonly RuntimeSupervisorOptions _supervisor;
    private readonly ServiceIdentity _identity;
    private readonly IReadOnlyDictionary<string, SandboxState> _sandboxes;

    public CompilerSandboxExecutor(IDockerEngineClient docker, IOptions<RuntimeSupervisorOptions> supervisor, ServiceIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(docker);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(identity);
        _docker = docker;
        _supervisor = supervisor.Value;
        _identity = identity;
        _sandboxes = _supervisor.CompilerSandboxes.ToDictionary(static options => options.Id, static options => new SandboxState(options), StringComparer.Ordinal);
    }

    public async Task<byte[]> ExecuteAsync(string sandboxId, Stream request, long? contentLength, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxId);
        ArgumentNullException.ThrowIfNull(request);
        if (!_sandboxes.TryGetValue(sandboxId, out var sandbox))
            throw new CompilerSandboxException("compiler-sandbox-not-found", StatusCodes.Status404NotFound, "The requested compiler sandbox is not installed.");
        if (contentLength is < 0 || contentLength > sandbox.Options.MaximumRequestBytes)
            throw new CompilerSandboxException("compiler-sandbox-request-limit", StatusCodes.Status413PayloadTooLarge, "The compiler sandbox request exceeds its byte limit.");
        // Take the slot before buffering the body, so requests refused for capacity hold no request memory.
        if (!await sandbox.Slots.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new CompilerSandboxException("compiler-sandbox-capacity", StatusCodes.Status429TooManyRequests, "Compiler sandbox capacity is exhausted.");
        try
        {
            var requestBytes = await ReadBoundedAsync(request, sandbox.Options.MaximumRequestBytes, cancellationToken).ConfigureAwait(false);
            return await ExecuteCoreAsync(sandbox.Options, requestBytes, cancellationToken).ConfigureAwait(false);
        }
        finally { sandbox.Slots.Release(); }
    }

    public void Dispose()
    {
        foreach (var sandbox in _sandboxes.Values)
            sandbox.Dispose();
    }

    private async Task<byte[]> ExecuteCoreAsync(CompilerSandboxOptions sandbox, byte[] request, CancellationToken cancellationToken)
    {
        var jobId = $"compiler-{Guid.NewGuid():N}";
        string? materializerContainerId = null;
        string? containerId = null;
        string? workspaceVolumeName = null;
        Exception? failure = null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(sandbox.MaximumDurationSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            var isolation = sandbox.Isolation;
            await using var archive = CreateRequestArchive(request, RuntimeContainerIsolation.ResolveWorkspaceOwner(isolation));
            var policy = sandbox.CreateSecurityPolicy();
            var materialization = await _docker.MaterializeWorkspaceAsync(jobId, _identity.ReleaseId, sandbox.ExpectedImageId, archive, policy, isolation, _supervisor.ContainerLabel, _supervisor.ResourceScope, cancellationToken: linked.Token).ConfigureAwait(false);
            materializerContainerId = materialization.MaterializerContainerId;
            workspaceVolumeName = materialization.VolumeName;
            var environment = new Dictionary<string, string>(StringComparer.Ordinal) { ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_GCHeapHardLimit"] = sandbox.MemoryBytes.ToString("x", System.Globalization.CultureInfo.InvariantCulture), ["DOTNET_NOLOGO"] = "1", ["HOME"] = "/tmp", ["XDG_CACHE_HOME"] = "/tmp/xdg-cache" };
            var spec = new RuntimeContainerSpec($"sln-compiler-{Guid.NewGuid():N}", jobId, _identity.ReleaseId, sandbox.ExpectedImageId, sandbox.Command, environment, policy, _supervisor.ContainerLabel, _supervisor.ResourceScope, workspaceVolumeName, IsolationKind: isolation, WinePrefixPath: sandbox.WinePrefixPath);
            containerId = await _docker.CreateContainerAsync(spec, linked.Token).ConfigureAwait(false);
            await using var output = await _docker.AttachContainerOutputAsync(containerId, linked.Token).ConfigureAwait(false);
            await _docker.StartContainerAsync(containerId, linked.Token).ConfigureAwait(false);
            await RemoveContainerAsync(materializerContainerId, linked.Token).ConfigureAwait(false);
            materializerContainerId = null;
            var outputTask = ReadBoundedAsync(output, sandbox.MaximumResponseBytes, linked.Token);
            var exitTask = _docker.WaitContainerAsync(containerId, linked.Token);
            if (await Task.WhenAny(outputTask, exitTask).ConfigureAwait(false) == outputTask && outputTask.IsFaulted) { ObserveFault(exitTask); await outputTask.ConfigureAwait(false); }
            RuntimeContainerExit exit;
            try { exit = await exitTask.ConfigureAwait(false); } catch { ObserveFault(outputTask); throw; }
            var response = await outputTask.ConfigureAwait(false);
            if (exit.OomKilled)
                throw new CompilerSandboxException("compiler-sandbox-memory-limit", StatusCodes.Status507InsufficientStorage, "The compiler sandbox exceeded its memory limit.");
            if (exit.StatusCode != 0 || !string.IsNullOrWhiteSpace(exit.Error))
                throw new CompilerSandboxException("compiler-sandbox-process-failed", StatusCodes.Status503ServiceUnavailable, "The compiler sandbox process failed.");
            if (response.Length == 0)
                throw new CompilerSandboxException("compiler-sandbox-protocol", StatusCodes.Status503ServiceUnavailable, "The compiler sandbox returned an empty response.");
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { failure = new OperationCanceledException(cancellationToken); throw; }
        catch (OperationCanceledException) { failure = new CompilerSandboxException("compiler-sandbox-timeout", StatusCodes.Status504GatewayTimeout, "The compiler sandbox deadline elapsed."); throw failure; }
        catch (CompilerSandboxException exception) { failure = exception; throw; }
        catch (Exception exception) when (exception is DockerEngineException or IOException or InvalidDataException) { failure = new CompilerSandboxException("compiler-sandbox-unavailable", StatusCodes.Status503ServiceUnavailable, "The compiler sandbox is unavailable.", exception); throw failure; }
        finally { await CleanupAsync(containerId, materializerContainerId, workspaceVolumeName, failure).ConfigureAwait(false); }
    }

    private async Task CleanupAsync(string? containerId, string? materializerContainerId, string? workspaceVolumeName, Exception? failure)
    {
        Exception? cleanupFailure = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        foreach (var id in new[] { containerId, materializerContainerId }.Where(static id => id is not null))
        {
            try { await _docker.RemoveContainerAsync(id!, timeout.Token).ConfigureAwait(false); }
            catch (Exception exception) { cleanupFailure ??= exception; }
        }
        if (workspaceVolumeName is not null)
        {
            try { await _docker.RemoveWorkspaceVolumeAsync(workspaceVolumeName, timeout.Token).ConfigureAwait(false); }
            catch (Exception exception) { cleanupFailure ??= exception; }
        }
        if (failure is null && cleanupFailure is not null)
            throw new CompilerSandboxException("compiler-sandbox-cleanup", StatusCodes.Status503ServiceUnavailable, "The compiler sandbox could not be cleaned up.", cleanupFailure);
    }

    private async Task RemoveContainerAsync(string containerId, CancellationToken cancellationToken) => await _docker.RemoveContainerAsync(containerId, cancellationToken).ConfigureAwait(false);

    private static MemoryStream CreateRequestArchive(byte[] request, RuntimeWorkspaceOwner owner)
    {
        var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, TarEntryFormat.Ustar, leaveOpen: true))
        {
            var entry = new UstarTarEntry(TarEntryType.RegularFile, "request.json") { DataStream = new MemoryStream(request, writable: false), Gid = owner.Gid, Uid = owner.Uid, Mode = UnixFileMode.UserRead, ModificationTime = DateTimeOffset.UnixEpoch, GroupName = string.Empty, UserName = string.Empty };
            writer.WriteEntry(entry);
        }
        archive.Position = 0;
        return archive;
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream input, int maximumBytes, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return output.ToArray();
            if (output.Length + read > maximumBytes)
                throw new CompilerSandboxException("compiler-sandbox-output-limit", StatusCodes.Status413PayloadTooLarge, "The compiler sandbox response exceeds its byte limit.");
            output.Write(buffer, 0, read);
        }
    }

    private static void ObserveFault(Task task) => _ = task.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private sealed class SandboxState(CompilerSandboxOptions options) : IDisposable
    {
        public CompilerSandboxOptions Options { get; } = options;
        public SemaphoreSlim Slots { get; } = new(options.MaximumConcurrentJobs, options.MaximumConcurrentJobs);
        public void Dispose() => Slots.Dispose();
    }
}

public sealed class CompilerSandboxException(string code, int statusCode, string publicMessage, Exception? innerException = null) : Exception(publicMessage, innerException)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
    public string PublicMessage { get; } = publicMessage;
}
