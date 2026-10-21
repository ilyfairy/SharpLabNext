using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.Lisp;

/// <summary>The sandboxed compiler: the Supervisor starts the worker image with <see cref="ChildArgument"/> and the request file.</summary>
public static class LispCompilerChild
{
    public const string ChildArgument = "--sharplabnext-lisp-compiler-child";
    public const string SandboxRequestPath = "/workspace/request.json";

    public static bool IsInvocation(string[] args) => args.Length == 2 && string.Equals(args[0], ChildArgument, StringComparison.Ordinal) && string.Equals(args[1], SandboxRequestPath, StringComparison.Ordinal);

    internal static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        WorkerConfiguration.AddCompilerPins(builder.Configuration);
        return builder;
    }

    public static async Task RunAsync(WebApplicationBuilder builder, string requestPath)
    {
        if (!string.Equals(requestPath, SandboxRequestPath, StringComparison.Ordinal))
            throw new InvalidDataException("The Lisp compiler sandbox request path is invalid.");
        var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "language-worker.json"));
        var settings = LispSettings.FromConfiguration(builder.Configuration);
        var compiler = new LispCompiler(settings, manifest, CompilerWorkerIdentity.FromConfiguration(builder.Configuration));
        await using var input = new FileStream(requestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await CompilerChildHost.RunAsync<BuildRequest, LispCompilerResponse>(input, Console.OpenStandardOutput(), settings.BuildProcess, "DotCL", compiler.CompileAsync).ConfigureAwait(false);
    }
}
