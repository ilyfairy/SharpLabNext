using SharpLabNext.ArtifactStore.Client;
using SharpLabNext.Contracts;
using SharpLabNext.InternalServices;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Observability;
using SharpLabNext.Worker.FSharp;
using SharpLabNext.Worker.FSharp.Compiler;
using SharpLabNext.WorkerHost;

if (FSharpBuildChild.IsInvocation(args))
{
    await FSharpBuildChild.RunAsync(WebApplication.CreateBuilder([]));
    return;
}

var builder = WebApplication.CreateBuilder(args);
var internalServiceAuthentication = InternalServiceAuthenticationOptions.FromConfiguration(builder.Configuration, builder.Environment);
var settings = FSharpWorkerSettings.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);
if (!settings.BuildProcess.Enabled && !builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Worker:BuildProcess:Enabled can only be false in Development.");
var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "language-worker.json"));
var identity = new ServiceIdentity(manifest.WorkerId, ServiceKind.ToolchainWorker, settings.Identity.ReleaseId, ProtocolVersion.WorkerV1, manifest.Capabilities, "ready");

builder.AddSharpLabNextObservability(identity.Id, identity.ReleaseId);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(settings.Identity);
builder.Services.AddSingleton(settings.CompilationLimits);
builder.Services.AddSingleton(settings.AstLimits);
builder.Services.AddSingleton(settings.LspLimits);
builder.Services.AddSingleton(settings.BuildProcess);
builder.Services.AddSingleton(settings.DevelopmentArtifactEnvelope);
builder.Services.AddSingleton(settings.ArtifactPublishing);
builder.Services.AddHttpClient<IArtifactStoreClient, ArtifactStoreClient>(client =>
{
    client.BaseAddress = settings.ArtifactPublishing.BaseAddress;
    client.Timeout = Timeout.InfiniteTimeSpan;
    internalServiceAuthentication.ConfigureClient(client);
});
builder.Services.AddSingleton(new FSharpReferenceSetProvider(settings.ReferenceSets));
builder.Services.AddSingleton<FSharpCompilerFacade>();
builder.Services.AddSingleton<FSharpBuildService>();
builder.Services.AddSingleton<ICompilerProcessRunner>(new CompilerProcessRunner(settings.BuildProcess));
builder.Services.AddSingleton<IFSharpBuildExecutor, FSharpBuildProcessExecutor>();
builder.Services.AddSingleton<FSharpArtifactPublisher>();
builder.Services.AddSingleton<FSharpLanguageSessionManager>();
builder.Services.AddSingleton<ILanguageWorkerHealthCheck, FSharpCompilerIdentityHealthCheck>();
builder.Services.AddSingleton<ILanguageWorkerHealthCheck, FSharpReferenceSetHealthCheck>();
builder.Services.AddHostedService<FSharpReferenceSetWarmupService>();
var compilerIdentity = new Dictionary<string, string>(StringComparer.Ordinal) { ["compilerVersion"] = FSharpCompilerFacade.LoadedCompilerVersion, ["fsharpCoreVersion"] = FSharpCompilerFacade.FSharpCorePackageVersion };
builder.Services.AddSharpLabNextLanguageWorker<FSharpLanguageWorkerBuildService, FSharpLanguageWorkerSessionService>(identity, manifest, services => LanguageWorkerHostMetadata.Create(identity.Id, services.GetRequiredService<FSharpWorkerIdentity>().WorkerImageId, services.GetRequiredService<FSharpReferenceSetProvider>().Installed, compilerIdentity));

var app = builder.Build();
app.MapSharpLabNextLanguageWorker();
app.Run();

public partial class Program;
