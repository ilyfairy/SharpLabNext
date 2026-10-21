using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Worker.Hosting;
using SharpLabNext.Worker.JSharp;

var builder = WebApplication.CreateBuilder(args);
var settings = JSharpSettings.FromConfiguration(builder.Configuration);
if (!File.Exists(settings.CompilerHostPath) || !File.Exists(settings.CompilerPath))
    throw new InvalidOperationException("The operator-supplied J# compiler environment is missing.");

builder.Services.AddSingleton(settings);
builder.Services.AddSharpLabNextExternalCompiler(JSharpToolchain.CompilerOptions(settings), ExternalCompilerSettings.FromConfiguration(builder.Configuration, "sharplabnext-jsharp"));
builder.AddSharpLabNextCompilerWorker<JSharpToolchain>([JSharpToolchain.ReferenceSet]);

var app = builder.Build();
app.MapSharpLabNextLanguageWorker(mapLanguageSessions: false);
app.Run();

public partial class Program;
