using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Worker.CppCli;
using SharpLabNext.Worker.Hosting;

var builder = WebApplication.CreateBuilder(args);
var settings = CppCliSettings.FromConfiguration(builder.Configuration);
if (!File.Exists(settings.CompilerPath))
    throw new InvalidOperationException("The fixed MSVC C++/CLI compiler is missing.");

builder.Services.AddSingleton(settings);
builder.Services.AddSharpLabNextExternalCompiler(CppCliToolchain.CompilerOptions(settings), ExternalCompilerSettings.FromConfiguration(builder.Configuration, "sharplabnext-cppcli", CppCliToolchain.DefaultLimits));
builder.AddSharpLabNextCompilerWorker<CppCliToolchain>([CppCliToolchain.ReferenceSet]);

var app = builder.Build();
app.MapSharpLabNextLanguageWorker(mapLanguageSessions: false);
app.Run();

public partial class Program;
