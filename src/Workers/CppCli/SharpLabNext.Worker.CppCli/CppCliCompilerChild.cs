using Microsoft.Extensions.Logging.Abstractions;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.CppCli;

/// <summary>The sandboxed side of a build: validates the request again and runs cl in a private job directory.</summary>
public sealed class CppCliCompiler(IExternalCompiler compiler, CppCliSettings settings, CompilerWorkerIdentity identity)
{
    public async Task<CppCliCompilerResponse> CompileAsync(BuildRequest request, CancellationToken cancellationToken)
    {
        var workspace = WorkspaceValidator.Validate(request, CppCliToolchain.Policy, identity.CompilerFor(request.ToolchainId).Version);
        var remaining = request.DeadlineUtc - DateTimeOffset.UtcNow;
        using var deadline = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var compiled = await compiler.CompileAsync(CppCliToolchain.CreateJob(settings, workspace), linked.Token).ConfigureAwait(false);
        return new CppCliCompilerResponse(compiled.Succeeded, compiled.Diagnostics, compiled.Succeeded ? compiled.Outputs[CppCliToolchain.OutputPath] : []);
    }
}

/// <summary>The sandboxed compiler: the Supervisor starts the worker image with <see cref="ChildArgument"/> and the request file.</summary>
public static class CppCliCompilerChild
{
    public const string ChildArgument = "--sharplabnext-cppcli-compiler-child";
    public const string SandboxRequestPath = "/workspace/request.json";

    public static bool IsInvocation(string[] args) => args.Length == 2 && string.Equals(args[0], ChildArgument, StringComparison.Ordinal) && string.Equals(args[1], SandboxRequestPath, StringComparison.Ordinal);

    internal static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        WorkerConfiguration.AddCompilerPins(builder.Configuration);
        return builder;
    }

    // The response travels on standard output, so nothing here may log to the console.
    public static async Task RunAsync(WebApplicationBuilder builder, string requestPath)
    {
        if (!string.Equals(requestPath, SandboxRequestPath, StringComparison.Ordinal))
            throw new InvalidDataException("The C++/CLI compiler sandbox request path is invalid.");
        var configuration = builder.Configuration;
        var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "language-worker.json"));
        var settings = CppCliSettings.FromConfiguration(configuration);
        using var process = new ExternalCompilerProcess(CppCliToolchain.CompilerOptions(settings), ExternalCompilerSettings.FromConfiguration(configuration, "sharplabnext-cppcli", CppCliToolchain.DefaultLimits), manifest, NullLogger<ExternalCompilerProcess>.Instance);
        var compiler = new CppCliCompiler(process, settings, CompilerWorkerIdentity.FromConfiguration(configuration));
        await using var input = new FileStream(requestPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await CompilerChildHost.RunAsync<BuildRequest, CppCliCompilerResponse>(input, Console.OpenStandardOutput(), WorkerConfiguration.BuildProcess(configuration), "C++/CLI", compiler.CompileAsync).ConfigureAwait(false);
    }
}
