using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Observability;
using SharpLabNext.SampleLanguage.Worker;

var builder = WebApplication.CreateBuilder(args);
var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "language-worker.json"));
var compilerIdentity = CompilerWorkerIdentity.FromConfiguration(builder.Configuration, MiniLanguageToolchain.Compiler);
var identity = new ServiceIdentity(manifest.WorkerId, ServiceKind.ToolchainWorker, compilerIdentity.ReleaseId, ProtocolVersion.WorkerV1, manifest.Capabilities, "ready");

builder.AddSharpLabNextObservability(identity.Id, identity.ReleaseId);
builder.Services.AddSharpLabNextCompilerWorker<MiniLanguageToolchain>(identity, manifest, LanguageWorkerHostMetadata.Create(identity.Id, compilerIdentity.WorkerImageId), compilerIdentity);
builder.Services.AddSingleton<ILanguageWorkerSessionService, MiniLanguageSessionService>();

var app = builder.Build();
app.MapSharpLabNextLanguageWorker();
app.Run();

public partial class Program;
