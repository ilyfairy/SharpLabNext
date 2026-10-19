using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.Lisp;

public static class LispCompilerChild
{
    public const string ChildArgument = "--sharplabnext-lisp-compiler-child";
    public const string SandboxRequestPath = "/workspace/request.json";

    public static bool IsInvocation(string[] args) => args.Length == 2 && string.Equals(args[0], ChildArgument, StringComparison.Ordinal) && string.Equals(args[1], SandboxRequestPath, StringComparison.Ordinal);

    internal static WebApplicationBuilder CreateBuilder() => WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });

    public static async Task RunAsync(WebApplicationBuilder builder, string requestPath)
    {
        if (!string.Equals(requestPath, SandboxRequestPath, StringComparison.Ordinal))
            throw new InvalidDataException("The Lisp compiler sandbox request path is invalid.");
        var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "language-worker.json"));
        var settings = LispWorkerSettings.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);
        var compiler = new LispCompiler(settings, manifest);
        var output = Console.OpenStandardOutput();
        try
        {
            await using var input = new FileStream(requestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var request = await CompilerChildProtocol.ReadRequestAsync<BuildRequest>(input, settings.BuildProcess.MaximumRequestBytes, CancellationToken.None).ConfigureAwait(false);
            var response = await compiler.CompileAsync(request, CancellationToken.None).ConfigureAwait(false);
            await CompilerChildProtocol.WriteSuccessAsync(output, response, settings.BuildProcess.MaximumResponseBytes, CancellationToken.None).ConfigureAwait(false);
        }
        catch (LispBuildRequestValidationException exception)
        {
            await WriteFailureAsync(CompilerChildFailureKind.InvalidRequest, exception.Message).ConfigureAwait(false);
        }
        catch (LispReferenceSetUnavailableException exception)
        {
            await WriteFailureAsync(CompilerChildFailureKind.ReferenceSetUnavailable, exception.Message).ConfigureAwait(false);
        }
        catch (LispBuildOutputLimitExceededException exception)
        {
            await WriteFailureAsync(CompilerChildFailureKind.OutputLimitExceeded, exception.Message).ConfigureAwait(false);
        }
        catch (LispCompilerFailureException exception)
        {
            await WriteFailureAsync(CompilerChildFailureKind.CompilerFailure, exception.Message).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await WriteFailureAsync(CompilerChildFailureKind.DeadlineExceeded, "The DotCL compiler process deadline elapsed.").ConfigureAwait(false);
        }
        catch (Exception)
        {
            await WriteFailureAsync(CompilerChildFailureKind.Internal, "The Lisp compiler process failed.").ConfigureAwait(false);
        }

        async Task WriteFailureAsync(CompilerChildFailureKind kind, string message) => await CompilerChildProtocol.WriteFailureAsync<LispCompilerResponse>(output, kind, message, settings.BuildProcess.MaximumResponseBytes, CancellationToken.None).ConfigureAwait(false);
    }
}
