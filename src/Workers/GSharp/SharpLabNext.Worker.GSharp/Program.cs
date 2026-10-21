using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Worker.GSharp;
using SharpLabNext.Worker.Hosting;

var builder = WebApplication.CreateBuilder(args);
WorkerConfiguration.AddCompilerPins(builder.Configuration);
var settings = GSharpSettings.FromConfiguration(builder.Configuration);
foreach (var (toolchainId, paths) in settings.Toolchains)
{
    if (!File.Exists(paths.CompilerAssemblyPath))
        throw new InvalidOperationException($"The fixed G# compiler assembly for '{toolchainId}' is missing.");
    if (!File.Exists(paths.LanguageServerAssemblyPath))
        throw new InvalidOperationException($"The fixed G# language server assembly for '{toolchainId}' is missing.");
}
var referenceSets = ReferenceSetCatalog.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(referenceSets);
builder.Services.AddSharpLabNextExternalCompiler(GSharpToolchain.CompilerOptions, ExternalCompilerSettings.FromConfiguration(builder.Configuration, "sharplabnext-gsharp", GSharpToolchain.DefaultLimits));
builder.Services.AddSharpLabNextStdioLanguageServer<GSharpLanguageServer>(LanguageServerSettings.FromConfiguration(builder.Configuration, "sharplabnext-gsharp", GSharpToolchain.DefaultLimits));
var manifest = builder.AddSharpLabNextCompilerWorker<GSharpToolchain>(referenceSets.Installed);
if (!manifest.ToolchainIds.Order(StringComparer.Ordinal).SequenceEqual(settings.Toolchains.Keys.Order(StringComparer.Ordinal), StringComparer.Ordinal))
    throw new InvalidOperationException("The configured G# toolchain profiles do not match the capability manifest.");
GSharpToolchain.ValidatePins(CompilerWorkerIdentity.FromConfiguration(builder.Configuration), manifest.ToolchainIds);

var app = builder.Build();
app.MapSharpLabNextLanguageWorker();
app.Run();

public partial class Program;
