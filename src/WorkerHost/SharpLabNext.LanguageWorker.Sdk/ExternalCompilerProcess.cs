using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SharpLabNext.Contracts;

namespace SharpLabNext.LanguageWorker.Sdk;

/// <summary>
/// How to read an external command-line compiler: its name in messages, its diagnostic source and formats, and the files that
/// must exist before it can start. <see cref="LocatedDiagnostic"/> has the groups path, line, column (optional), endLine and
/// endColumn (optional), severity, code and message; <see cref="LocationlessDiagnostic"/> has severity, code and message.
/// </summary>
public sealed record ExternalCompilerOptions(string DisplayName, string DiagnosticSource, string FallbackDiagnosticCode, Regex LocatedDiagnostic, Regex LocationlessDiagnostic)
{
    public IReadOnlyList<string> RequiredFiles { get; init; } = [];

    /// <summary>Adjusts the parsed diagnostics (for example drops noise that only accompanies a real error).</summary>
    public Action<List<Diagnostic>>? AdjustDiagnostics { get; init; }
}

/// <summary>Where compiler jobs run and how much each process may use (<c>Worker:WorkRoot</c> and the process limits).</summary>
public sealed record ExternalCompilerSettings(string WorkRoot, CompilerProcessLimits Limits)
{
    public static ExternalCompilerSettings FromConfiguration(IConfiguration configuration, string defaultWorkRootName, CompilerProcessLimits? defaultLimits = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var workRoot = WorkerConfiguration.Section(configuration)["WorkRoot"] ?? Path.Combine(Path.GetTempPath(), defaultWorkRootName);
        return new ExternalCompilerSettings(Path.GetFullPath(Environment.ExpandEnvironmentVariables(workRoot)), CompilerProcessLimits.FromConfiguration(configuration, defaultLimits));
    }
}

/// <summary>One compilation: the workspace sources are written to a private job directory, then the command runs there.</summary>
/// <param name="OutputFiles">Relative paths the compiler must produce; their directories are created before it starts.</param>
/// <param name="CreateCommand">Builds the process for the job directory (see <see cref="ExternalCompilerCommand"/>).</param>
public sealed record ExternalCompilerJob(ValidatedWorkspace Workspace, IReadOnlyList<string> OutputFiles, Func<string, ProcessStartInfo> CreateCommand);

public sealed record ExternalCompilerResult(bool Succeeded, IReadOnlyList<Diagnostic> Diagnostics, IReadOnlyDictionary<string, byte[]> Outputs);

public interface IExternalCompiler
{
    Task<ExternalCompilerResult> CompileAsync(ExternalCompilerJob job, CancellationToken cancellationToken);
}

public static class ExternalCompilerServiceCollectionExtensions
{
    public static IServiceCollection AddSharpLabNextExternalCompiler(this IServiceCollection services, ExternalCompilerOptions options, ExternalCompilerSettings settings)
    {
        services.AddSingleton(settings);
        return services.AddSingleton<IExternalCompiler>(provider => new ExternalCompilerProcess(options, settings, provider.GetRequiredService<LanguageWorkerCapabilityManifest>(), provider.GetRequiredService<ILogger<ExternalCompilerProcess>>()));
    }
}

public static class ExternalCompilerCommand
{
    /// <summary>A compiler process that sees only the named host variables plus <paramref name="variables"/>; arguments are passed literally.</summary>
    public static ProcessStartInfo Create(string executable, string workingDirectory, IEnumerable<string> inheritedVariables, IReadOnlyDictionary<string, string> variables, IEnumerable<string> arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = executable, WorkingDirectory = workingDirectory, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        var inherited = startInfo.Environment.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        startInfo.Environment.Clear();
        foreach (var name in inheritedVariables)
        {
            if (inherited.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
                startInfo.Environment[name] = value;
        }
        foreach (var (name, value) in variables)
            startInfo.Environment[name] = value;
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    public static void RequireRelativePath(string path, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.Contains(':') || path.Replace('\\', '/').Split('/').Any(static segment => segment is "" or "." or ".."))
            throw new ArgumentException("Compiler source and output paths must be safe relative paths.", parameterName);
    }
}

/// <summary>
/// Runs an external compiler in a private job directory: one process per build up to the worker's concurrency, a combined
/// output budget, a working-set limit and cancellation all kill the whole process tree; outputs are read within the artifact limit.
/// </summary>
public sealed partial class ExternalCompilerProcess : IExternalCompiler, IDisposable
{
    private static readonly TimeSpan OutputDrainTimeout = TimeSpan.FromSeconds(5);
    private readonly ExternalCompilerOptions _options;
    private readonly ExternalCompilerSettings _settings;
    private readonly LanguageWorkerCapabilityManifest _manifest;
    private readonly ILogger<ExternalCompilerProcess> _logger;
    private readonly SemaphoreSlim _concurrency;
    private int _startedProcessCount;

    public ExternalCompilerProcess(ExternalCompilerOptions options, ExternalCompilerSettings settings, LanguageWorkerCapabilityManifest manifest, ILogger<ExternalCompilerProcess> logger)
    {
        _options = options;
        _settings = settings;
        _manifest = manifest;
        _logger = logger;
        _concurrency = new SemaphoreSlim(manifest.Limits.MaximumConcurrentBuilds, manifest.Limits.MaximumConcurrentBuilds);
    }

    public int StartedProcessCount => Volatile.Read(ref _startedProcessCount);

    public async Task<ExternalCompilerResult> CompileAsync(ExternalCompilerJob job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var name = _options.DisplayName;
        if (_options.RequiredFiles.Any(static path => !File.Exists(path)))
            throw new LanguageWorkerRequestException("compiler-unavailable", $"The {name} compiler is unavailable.", StatusCodes.Status503ServiceUnavailable);
        if (!await _concurrency.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            throw new LanguageWorkerRequestException("compiler-capacity-exhausted", $"{name} compiler process capacity is exhausted.", StatusCodes.Status429TooManyRequests);

        string? jobRoot = null;
        try
        {
            Directory.CreateDirectory(_settings.WorkRoot);
            jobRoot = Path.Combine(_settings.WorkRoot, $"build-{Guid.NewGuid():N}");
            Directory.CreateDirectory(jobRoot);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(jobRoot, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            foreach (var file in job.Workspace.Files)
            {
                var fullPath = JobPath(jobRoot, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                await File.WriteAllTextAsync(fullPath, file.Text, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            }
            foreach (var output in job.OutputFiles)
                Directory.CreateDirectory(Path.GetDirectoryName(JobPath(jobRoot, output))!);

            var execution = await ExecuteAsync(job.CreateCommand(jobRoot), cancellationToken).ConfigureAwait(false);
            if (execution.OutputLimitExceeded)
                throw new LanguageWorkerRequestException("compiler-output-limit", $"The {name} compiler exceeded its process output limit.", StatusCodes.Status413PayloadTooLarge);

            var snapshot = job.Workspace.Snapshot;
            var diagnostics = ParseDiagnostics(execution.StandardOutput, execution.StandardError, jobRoot, job.Workspace.Files.Select(static file => file.Path).ToArray(), snapshot.Revision, snapshot.SelectionRevision, _settings.Limits.MaximumDiagnostics, _options);
            if (execution.ExitCode != 0)
            {
                if (diagnostics.Count == 0)
                    diagnostics = [CreateDiagnostic(_options, _options.FallbackDiagnosticCode, DiagnosticSeverity.Error, PublicText(string.IsNullOrWhiteSpace(execution.StandardError) ? execution.StandardOutput : execution.StandardError, jobRoot), null, null, snapshot.Revision, snapshot.SelectionRevision)];
                return new ExternalCompilerResult(false, diagnostics, new Dictionary<string, byte[]>());
            }

            var outputs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var output in job.OutputFiles)
                outputs[output] = await ReadBoundedAsync(JobPath(jobRoot, output), cancellationToken).ConfigureAwait(false);
            return new ExternalCompilerResult(true, diagnostics, outputs);
        }
        finally
        {
            if (jobRoot is not null)
                DeleteJobRoot(jobRoot);
            _concurrency.Release();
        }
    }

    public void Dispose() => _concurrency.Dispose();

    /// <summary>Maps compiler output lines to workspace diagnostics, stopping at <paramref name="maximumDiagnostics"/>.</summary>
    public static List<Diagnostic> ParseDiagnostics(string standardOutput, string standardError, string jobRoot, IReadOnlyList<string> sourcePaths, long workspaceRevision, long selectionRevision, int maximumDiagnostics, ExternalCompilerOptions options)
    {
        var diagnostics = new List<Diagnostic>();
        foreach (var line in EnumerateLines(standardOutput).Concat(EnumerateLines(standardError)))
        {
            if (diagnostics.Count >= maximumDiagnostics)
                break;
            var match = options.LocatedDiagnostic.Match(line);
            if (match.Success)
            {
                var startLine = Math.Max(0, ParseCoordinate(match, "line") - 1);
                var startCharacter = Math.Max(0, ParseCoordinate(match, "column") - 1);
                var range = match.Groups["endLine"].Success
                    ? new TextRange(startLine, startCharacter, Math.Max(startLine, ParseCoordinate(match, "endLine") - 1), Math.Max(startCharacter, ParseCoordinate(match, "endColumn") - 1))
                    : new TextRange(startLine, startCharacter, startLine, startCharacter + 1);
                diagnostics.Add(CreateDiagnostic(options, match.Groups["code"].Value, Severity(match.Groups["severity"].Value), PublicText(match.Groups["message"].Value, jobRoot, 4096), MapPath(match.Groups["path"].Value, sourcePaths), range, workspaceRevision, selectionRevision));
                continue;
            }
            match = options.LocationlessDiagnostic.Match(line);
            if (match.Success)
                diagnostics.Add(CreateDiagnostic(options, match.Groups["code"].Value, Severity(match.Groups["severity"].Value), PublicText(match.Groups["message"].Value, jobRoot, 4096), null, null, workspaceRevision, selectionRevision));
        }
        options.AdjustDiagnostics?.Invoke(diagnostics);
        return diagnostics;
    }

    private static string JobPath(string jobRoot, string relativePath)
    {
        ExternalCompilerCommand.RequireRelativePath(relativePath, nameof(relativePath));
        var fullPath = Path.GetFullPath(Path.Combine(jobRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        return fullPath.StartsWith(jobRoot + Path.DirectorySeparatorChar, PathComparison()) ? fullPath : throw new InvalidOperationException("A compiler path escaped its private job directory.");
    }

    private async Task<ProcessExecution> ExecuteAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Process.Start returned false.");
            process.StandardInput.Close();
            Interlocked.Increment(ref _startedProcessCount);
        }
        catch (Exception exception)
        {
            throw new LanguageWorkerRequestException("compiler-unavailable", $"The {_options.DisplayName} compiler could not be started.", StatusCodes.Status503ServiceUnavailable, exception);
        }

        var outputBudget = new ProcessOutputBudget(_settings.Limits.MaximumProcessOutputBytes, () => Kill(process));
        var stdoutTask = CaptureAsync(process.StandardOutput.BaseStream, outputBudget);
        var stderrTask = CaptureAsync(process.StandardError.BaseStream, outputBudget);
        var exitTask = process.WaitForExitAsync(CancellationToken.None);
        try
        {
            while (!exitTask.IsCompleted)
            {
                await Task.WhenAny(exitTask, Task.Delay(_settings.Limits.MemoryPollIntervalMilliseconds, cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (exitTask.IsCompleted)
                    break;
                try
                {
                    process.Refresh();
                    if (process.WorkingSet64 > _settings.Limits.MaximumProcessWorkingSetBytes)
                    {
                        Kill(process);
                        throw new LanguageWorkerRequestException("compiler-memory-limit", $"The {_options.DisplayName} compiler exceeded its memory limit.", StatusCodes.Status429TooManyRequests);
                    }
                }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            await exitTask.ConfigureAwait(false);
        }
        catch
        {
            Kill(process);
            await exitTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ((Task)Task.WhenAll(stdoutTask, stderrTask)).WaitAsync(OutputDrainTimeout, CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }

        // The pipes close with the compiler unless a descendant inherited them, which must not hold the build and its slot.
        var output = Task.WhenAll(stdoutTask, stderrTask);
        try
        {
            await output.WaitAsync(OutputDrainTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            process.StandardOutput.Close();
            process.StandardError.Close();
            _ = output.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw new LanguageWorkerRequestException("compiler-failure", $"The {_options.DisplayName} compiler left its output open after it exited.", StatusCodes.Status503ServiceUnavailable);
        }
        return new ProcessExecution(process.ExitCode, stdoutTask.Result, stderrTask.Result, outputBudget.Exceeded);
    }

    private static async Task<string> CaptureAsync(Stream stream, ProcessOutputBudget budget)
    {
        using var result = new MemoryStream(Math.Min(budget.MaximumBytes, 16 * 1024));
        var buffer = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
                break;
            budget.Observe(read);
            if (result.Length < budget.MaximumBytes)
                result.Write(buffer, 0, Math.Min(read, budget.MaximumBytes - checked((int)result.Length)));
        }
        return Encoding.UTF8.GetString(result.GetBuffer(), 0, checked((int)result.Length));
    }

    private static IEnumerable<string> EnumerateLines(string value)
    {
        using var reader = new StringReader(value);
        while (reader.ReadLine() is { } line)
            yield return line.Trim();
    }

    private static string? MapPath(string rawPath, IReadOnlyList<string> sourcePaths)
    {
        var normalized = rawPath.Trim().Trim('"').Replace('\\', '/');
        foreach (var sourcePath in sourcePaths)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(normalized, sourcePath) || normalized.EndsWith('/' + sourcePath, StringComparison.OrdinalIgnoreCase))
                return sourcePath;
        }
        var fileName = normalized.Split('/').LastOrDefault();
        return sourcePaths.FirstOrDefault(path => StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(path), fileName));
    }

    private static Diagnostic CreateDiagnostic(ExternalCompilerOptions options, string code, DiagnosticSeverity severity, string message, string? filePath, TextRange? range, long workspaceRevision, long selectionRevision) => new(options.DiagnosticSource, code, severity, message, filePath, range, [], [], workspaceRevision, selectionRevision);

    private static DiagnosticSeverity Severity(string value) => value.ToLowerInvariant() switch
    {
        "warning" => DiagnosticSeverity.Warning,
        "error" or "fatal error" => DiagnosticSeverity.Error,
        _ => DiagnosticSeverity.Information
    };

    private static int ParseCoordinate(Match match, string name) => int.TryParse(match.Groups[name].Value, out var value) ? value : 1;

    private static string PublicText(string value, string jobRoot, int maximumCharacters = 1024)
    {
        var compact = value.Replace(jobRoot, ".", PathComparison()).Replace(jobRoot.Replace('\\', '/'), ".", PathComparison()).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return compact.Length <= maximumCharacters ? compact : compact[..maximumCharacters];
    }

    private async Task<byte[]> ReadBoundedAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0)
            throw new LanguageWorkerRequestException("compiler-invalid-output", $"The {_options.DisplayName} compiler did not produce its output.", StatusCodes.Status503ServiceUnavailable);
        if (info.Length > _manifest.Limits.MaximumArtifactBytes)
            throw new LanguageWorkerRequestException("artifact-too-large", $"The {_options.DisplayName} compiler output exceeds the configured artifact limit.", StatusCodes.Status413PayloadTooLarge);
        return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private void DeleteJobRoot(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            CompilerJobCleanupFailed(_logger, exception, _options.DisplayName, path);
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    private static StringComparison PathComparison() => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed record ProcessExecution(int ExitCode, string StandardOutput, string StandardError, bool OutputLimitExceeded);

    private sealed class ProcessOutputBudget(int maximumBytes, Action exceeded)
    {
        private int _observedBytes;
        private int _exceeded;

        public int MaximumBytes { get; } = maximumBytes;

        public bool Exceeded => Volatile.Read(ref _exceeded) != 0;

        public void Observe(int bytes)
        {
            if (Interlocked.Add(ref _observedBytes, bytes) <= MaximumBytes || Interlocked.Exchange(ref _exceeded, 1) != 0)
                return;
            exceeded();
        }
    }

    [LoggerMessage(EventId = 6501, Level = LogLevel.Warning, Message = "Failed to remove the {Compiler} compiler job directory {JobRoot}.")]
    private static partial void CompilerJobCleanupFailed(ILogger logger, Exception exception, string compiler, string jobRoot);
}
