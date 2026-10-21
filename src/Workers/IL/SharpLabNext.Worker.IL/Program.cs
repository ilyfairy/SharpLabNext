using SharpLabNext.ArtifactStore.Client;
using SharpLabNext.Contracts;
using SharpLabNext.InternalServices;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Observability;
using SharpLabNext.Worker.IL;
using SharpLabNext.Worker.IL.Compiler;

var builder = WebApplication.CreateBuilder(args);
var internalServiceAuthentication = InternalServiceAuthenticationOptions.FromConfiguration(builder.Configuration, builder.Environment);
var settings = IlWorkerSettings.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);
var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "language-worker.json"));
var identity = new ServiceIdentity(manifest.WorkerId, ServiceKind.ToolchainWorker, settings.Identity.ReleaseId, ProtocolVersion.WorkerV1, manifest.Capabilities, "ready");
var referenceSets = new IlReferenceSetProvider(settings.ReferenceSets);

builder.AddSharpLabNextObservability(identity.Id, identity.ReleaseId);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(settings.Identity);
builder.Services.AddSingleton(settings.CompilationLimits);
builder.Services.AddSingleton(settings.LspLimits);
builder.Services.AddSingleton(settings.DevelopmentArtifactEnvelope);
builder.Services.AddSingleton(settings.ArtifactPublishing);
builder.Services.AddHttpClient<IArtifactStoreClient, ArtifactStoreClient>(client =>
{
    client.BaseAddress = settings.ArtifactPublishing.BaseAddress;
    client.Timeout = Timeout.InfiniteTimeSpan;
    internalServiceAuthentication.ConfigureClient(client);
});
builder.Services.AddSingleton(referenceSets);
builder.Services.AddSingleton<IlAssemblerProcess>();
builder.Services.AddSingleton<IlBuildService>();
builder.Services.AddSingleton<IlArtifactPublisher>();
builder.Services.AddSingleton<IlLanguageService>();
builder.Services.AddSingleton<IlLanguageSessionManager>();
builder.Services.AddSingleton<ILanguageWorkerHealthCheck, IlAssemblerHealthCheck>();
builder.Services.AddSingleton<ILanguageWorkerHealthCheck, IlReferenceSetHealthCheck>();
builder.Services.AddSingleton<ILanguageWorkerHealthCheck, IlStorageHealthCheck>();
var compilerIdentity = new Dictionary<string, string>(StringComparer.Ordinal) { ["compilerVersion"] = IlCompilerProtocol.PackageVersion };
builder.Services.AddSharpLabNextLanguageWorker<IlLanguageWorkerBuildService, IlLanguageWorkerSessionService>(identity, manifest, services => LanguageWorkerHostMetadata.Create(identity.Id, services.GetRequiredService<IlWorkerIdentity>().WorkerImageId, services.GetRequiredService<IlReferenceSetProvider>().Installed, compilerIdentity));

var app = builder.Build();
app.MapSharpLabNextLanguageWorker();
app.Run();

public partial class Program;
