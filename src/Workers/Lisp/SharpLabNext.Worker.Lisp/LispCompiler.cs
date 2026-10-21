using System.ComponentModel;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.Lisp;

/// <summary>Runs inside the compiler sandbox: validates the request again and compiles the combined source with DotCL into a FASL.</summary>
public sealed class LispCompiler(LispSettings settings, LanguageWorkerCapabilityManifest manifest, CompilerWorkerIdentity identity)
{
    public async Task<LispCompilerResponse> CompileAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        var workspace = WorkspaceValidator.Validate(request, LispToolchain.Policy, identity.CompilerFor(request.ToolchainId).Version);
        ValidateCompilerInputs();
        Directory.CreateDirectory(settings.WorkRoot);
        var buildRoot = Path.Combine(settings.WorkRoot, $"build-{Guid.NewGuid():N}");
        Directory.CreateDirectory(buildRoot);
        try
        {
            var sourcePath = Path.Combine(buildRoot, "source.lisp");
            var outputPath = Path.Combine(buildRoot, LispToolchain.UserFaslName);
            await File.WriteAllTextAsync(sourcePath, CreateCombinedSource(workspace.Files), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
            var expression = $"(compile-file \"{LispStringLiteral(sourcePath)}\" :output-file \"{LispStringLiteral(outputPath)}\" :module-name \"SharpLabNext.User\")";
            var result = await RunDotclAsync(expression, buildRoot, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0 || !File.Exists(outputPath))
                return Failure(workspace, $"DotCL compilation failed{SanitizeCompilerOutput(result.StandardError, result.StandardOutput)}");
            // Compiling runs macros, which can write any amount: the size is checked before the module is read.
            if (new FileInfo(outputPath).Length > manifest.Limits.MaximumArtifactBytes)
                throw new LanguageWorkerRequestException("artifact-too-large", "The Lisp compiler output exceeds the configured artifact limit.", StatusCodes.Status413PayloadTooLarge);
            var fasl = await File.ReadAllBytesAsync(outputPath, cancellationToken).ConfigureAwait(false);
            if (!LooksLikeManagedPe(fasl))
                return Failure(workspace, "DotCL produced an invalid compiled module.");
            return new LispCompilerResponse(Environment.ProcessId, CompilationSucceeded: true, EmitSucceeded: true, fasl, Diagnostics: []);
        }
        finally
        {
            DeleteBuildDirectory(buildRoot);
        }
    }

    private async Task<DotclProcessResult> RunDotclAsync(string expression, string buildRoot, CancellationToken cancellationToken)
    {
        var cacheRoot = Path.Combine(buildRoot, "xdg-cache");
        Directory.CreateDirectory(cacheRoot);
        var startInfo = new ProcessStartInfo(settings.DotclRuntimePath)
        {
            WorkingDirectory = settings.DotclDirectory,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("--no-init");
        startInfo.ArgumentList.Add("--core");
        startInfo.ArgumentList.Add(settings.DotclCorePath);
        startInfo.ArgumentList.Add("--eval");
        startInfo.ArgumentList.Add(expression);
        startInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        startInfo.Environment["DOTNET_NOLOGO"] = "1";
        startInfo.Environment["HOME"] = "/tmp";
        startInfo.Environment["XDG_CACHE_HOME"] = cacheRoot;

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw CompilerFailure("The DotCL runtime could not be started.");
        }
        catch (Win32Exception exception)
        {
            throw CompilerFailure("The DotCL runtime could not be started.", exception);
        }

        using (process)
        {
            var standardOutput = ReadBoundedTextAsync(process.StandardOutput, settings.BuildProcess.MaximumStandardErrorBytes, CancellationToken.None);
            var standardError = ReadBoundedTextAsync(process.StandardError, settings.BuildProcess.MaximumStandardErrorBytes, CancellationToken.None);
            try
            {
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                await ObserveAsync(standardOutput).ConfigureAwait(false);
                await ObserveAsync(standardError).ConfigureAwait(false);
                throw;
            }
            return new DotclProcessResult(process.ExitCode, await standardOutput.ConfigureAwait(false), await standardError.ConfigureAwait(false));
        }
    }

    private void ValidateCompilerInputs()
    {
        RequireFile(settings.DotclRuntimePath, "DotCL runtime");
        RequireFile(settings.DotclCorePath, "DotCL core");
        RequireFile(Path.Combine(settings.DotclDirectory, LispToolchain.EntryAssembly), "DotCL runtime assembly");
    }

    private static string CreateCombinedSource(IReadOnlyList<ValidatedSourceFile> files)
    {
        var source = new StringBuilder();
        foreach (var file in files)
        {
            source.Append(";;; SharpLabNext source: ").Append(file.Path).Append('\n').Append(file.Text);
            if (file.Text.Length == 0 || file.Text[^1] is not ('\r' or '\n'))
                source.Append('\n');
            source.Append('\n');
        }
        return source.ToString();
    }

    private static LispCompilerResponse Failure(ValidatedWorkspace workspace, string message) => new(Environment.ProcessId, CompilationSucceeded: false, EmitSucceeded: false, Fasl: [], Diagnostics: [new Diagnostic("dotcl", "LISP001", DiagnosticSeverity.Error, message, WorkspaceValidator.NormalizeRelativePath(workspace.Snapshot.ActiveFile, "Lisp"), null, [], [], workspace.Snapshot.Revision, workspace.Snapshot.SelectionRevision)]);

    private static bool LooksLikeManagedPe(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var peReader = new PEReader(stream, PEStreamOptions.PrefetchMetadata);
            var corHeader = peReader.PEHeaders.CorHeader;
            return peReader.HasMetadata && corHeader is not null && (corHeader.Flags & CorFlags.NativeEntryPoint) == 0 && peReader.GetMetadataReader().IsAssembly;
        }
        catch (Exception exception) when (exception is BadImageFormatException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string LispStringLiteral(string path) => path.Replace("\\", "/", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string SanitizeCompilerOutput(string standardError, string standardOutput)
    {
        var text = string.Join(' ', new[] { standardError, standardOutput }.Where(static value => !string.IsNullOrWhiteSpace(value))).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length == 0 ? "." : $": {Limit(text, 2_000)}";
    }

    private static string Limit(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];

    private static void RequireFile(string path, string description)
    {
        if (!File.Exists(path))
            throw CompilerFailure($"The pinned {description} is unavailable.");
    }

    private static LanguageWorkerRequestException CompilerFailure(string message, Exception? innerException = null) => new("compiler-failure", message, StatusCodes.Status503ServiceUnavailable, innerException);

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception) { }
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception) { }
    }

    private static async Task<string> ReadBoundedTextAsync(StreamReader reader, int maximumBytes, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var buffer = new char[4096];
        var retainedBytes = 0;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            if (retainedBytes >= maximumBytes)
                continue;
            var chunk = new string(buffer, 0, read);
            var chunkBytes = Encoding.UTF8.GetByteCount(chunk);
            var remaining = maximumBytes - retainedBytes;
            if (chunkBytes <= remaining)
            {
                builder.Append(chunk);
                retainedBytes += chunkBytes;
                continue;
            }
            var length = chunk.Length;
            while (length > 0 && Encoding.UTF8.GetByteCount(chunk.AsSpan(0, length)) > remaining)
                length--;
            if (length > 0)
                builder.Append(chunk.AsSpan(0, length));
            retainedBytes = maximumBytes;
        }
        return builder.ToString();
    }

    private static void DeleteBuildDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private sealed record DotclProcessResult(int ExitCode, string StandardOutput, string StandardError);
}
