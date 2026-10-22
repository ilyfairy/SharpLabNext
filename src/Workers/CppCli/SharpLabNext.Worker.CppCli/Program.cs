using SharpLabNext.InternalServices;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Worker.CppCli;
using SharpLabNext.Worker.Hosting;
using SharpLabNext.WorkerHost;

if (CppCliCompilerChild.IsInvocation(args))
{
    await CppCliCompilerChild.RunAsync(CppCliCompilerChild.CreateBuilder(), args[1]);
    return;
}

var builder = WebApplication.CreateBuilder(args);
var internalServiceAuthentication = InternalServiceAuthenticationOptions.FromConfiguration(builder.Configuration, builder.Environment);
var sandbox = CppCliSandboxSettings.FromConfiguration(builder.Configuration);
builder.Services.AddHttpClient("cppcli-compiler-sandbox", client =>
{
    client.BaseAddress = sandbox.BaseAddress;
    client.Timeout = Timeout.InfiniteTimeSpan;
    internalServiceAuthentication.ConfigureClient(client);
});
builder.Services.AddSingleton<ICompilerProcessRunner>(services => new CompilerSandboxProcessRunner(services.GetRequiredService<IHttpClientFactory>().CreateClient("cppcli-compiler-sandbox"), sandbox.BuildProcess, CppCliToolchain.ToolchainId, CppCliCompilerChild.ChildArgument));
builder.AddSharpLabNextCompilerWorker<CppCliToolchain>([CppCliToolchain.ReferenceSet]);

var app = builder.Build();
app.MapSharpLabNextLanguageWorker(mapLanguageSessions: false);
app.Run();

public partial class Program;
