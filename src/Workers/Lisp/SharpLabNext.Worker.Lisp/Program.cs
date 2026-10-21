using SharpLabNext.InternalServices;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Worker.Hosting;
using SharpLabNext.Worker.Lisp;
using SharpLabNext.WorkerHost;

if (LispCompilerChild.IsInvocation(args))
{
    await LispCompilerChild.RunAsync(LispCompilerChild.CreateBuilder(), args[1]);
    return;
}

var builder = WebApplication.CreateBuilder(args);
var internalServiceAuthentication = InternalServiceAuthenticationOptions.FromConfiguration(builder.Configuration, builder.Environment);
var settings = LispSettings.FromConfiguration(builder.Configuration);
LispToolchain.ValidateRuntimeAssets(settings);
var referenceSets = ReferenceSetCatalog.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(referenceSets);
builder.Services.AddHttpClient("lisp-compiler-sandbox", client =>
{
    client.BaseAddress = settings.CompilerSandbox.BaseAddress;
    client.Timeout = Timeout.InfiniteTimeSpan;
    internalServiceAuthentication.ConfigureClient(client);
});
builder.Services.AddSingleton<ICompilerProcessRunner>(services => new CompilerSandboxProcessRunner(services.GetRequiredService<IHttpClientFactory>().CreateClient("lisp-compiler-sandbox"), settings.BuildProcess, settings.CompilerSandbox.Id, LispCompilerChild.ChildArgument));
builder.AddSharpLabNextCompilerWorker<LispToolchain>(referenceSets.Installed);

var app = builder.Build();
app.MapSharpLabNextLanguageWorker(mapLanguageSessions: false);
app.Run();

public partial class Program;
