using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.PeachPie;

/// <summary>The isolated compiler: the worker starts itself with <see cref="ChildArgument"/> and one request on standard input.</summary>
public static class PeachPieCompilerChild
{
    public const string ChildArgument = "--sharplabnext-peachpie-compiler-child";

    public static bool IsInvocation(string[] args) => args.Length == 1 && StringComparer.Ordinal.Equals(args[0], ChildArgument);

    public static async Task RunAsync(WebApplicationBuilder builder)
    {
        var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "language-worker.json"));
        var settings = PeachPieSettings.FromConfiguration(builder.Configuration, allowInProcess: true);
        var referenceSets = ReferenceSetCatalog.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);
        var compiler = new PeachPieCompiler(referenceSets, settings, manifest, CompilerWorkerIdentity.FromConfiguration(builder.Configuration, PeachPieToolchain.Compiler));
        await CompilerChildHost.RunAsync<BuildRequest, PeachPieCompilerResponse>(Console.OpenStandardInput(), Console.OpenStandardOutput(), settings.BuildProcess, "PeachPie", compiler.CompileAsync).ConfigureAwait(false);
    }
}
