using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Worker.Hosting;
using SharpLabNext.Worker.PeachPie;
using SharpLabNext.WorkerHost;

if (PeachPieCompilerChild.IsInvocation(args))
{
    await PeachPieCompilerChild.RunAsync(WebApplication.CreateBuilder([]));
    return;
}

var builder = WebApplication.CreateBuilder(args);
var settings = PeachPieSettings.FromConfiguration(builder.Configuration, allowInProcess: builder.Environment.IsDevelopment());
if (!File.Exists(settings.RuntimeAssemblyPath) || !File.Exists(settings.LibraryAssemblyPath) || !File.Exists(settings.MonoUnixNativeLibraryPath))
    throw new InvalidOperationException("The pinned PeachPie runtime support files are unavailable.");
var referenceSets = ReferenceSetCatalog.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(referenceSets);
builder.Services.AddSingleton<PeachPieCompiler>();
builder.Services.AddSingleton<ICompilerProcessRunner>(new CompilerProcessRunner(settings.BuildProcess));
builder.AddSharpLabNextCompilerWorker<PeachPieToolchain>(referenceSets.Installed, PeachPieToolchain.Compiler);

var app = builder.Build();
app.MapSharpLabNextLanguageWorker(mapLanguageSessions: false);
app.Run();

public partial class Program;
