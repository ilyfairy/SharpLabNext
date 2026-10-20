using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Observability;
using SharpLabNext.SampleLanguage.Worker;
using SharpLabNext.WorkerHost;

var builder = WebApplication.CreateBuilder(args);
var manifestPath = Path.Combine(AppContext.BaseDirectory, "language-worker.json");
var manifest = LanguageWorkerCapabilityManifestSerializer.Load(manifestPath);
var identity = new ServiceIdentity(manifest.WorkerId, ServiceKind.ToolchainWorker, builder.Configuration["ReleaseId"] ?? "content", ProtocolVersion.WorkerV1, manifest.Capabilities, "ready");
var workerIdentity = new MiniLanguageWorkerIdentity(identity.ReleaseId, manifest.WorkerId, builder.Configuration["Worker:CompilerVersion"] ?? MiniLanguageCompiler.Version, builder.Configuration["Worker:CompilerCommit"], builder.Configuration["Worker:WorkerImageId"] ?? $"sha256:{new string('0', 64)}");

builder.AddSharpLabNextObservability(identity.Id, identity.ReleaseId);
builder.Services.AddSingleton(workerIdentity);
builder.Services.AddSharpLabNextLanguageWorker<MiniLanguageBuildService, MiniLanguageSessionService>(identity, manifest, LanguageWorkerHostMetadata.Create(identity.Id, workerIdentity.WorkerImageId));

var app = builder.Build();
app.MapSharpLabNextLanguageWorker();
app.Run();

public partial class Program;
