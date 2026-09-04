using SharpLabNext.Contracts;
using SharpLabNext.InternalServices;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Observability;
using SharpLabNext.Worker.Lisp;
using SharpLabNext.WorkerHost;

if (LispCompilerChild.IsInvocation(args))
{
    await LispCompilerChild.RunAsync(LispCompilerChild.CreateBuilder(), args[1]);
    return;
}

var builder = WebApplication.CreateBuilder(args);
var internalServiceAuthentication = InternalServiceAuthenticationOptions.FromConfiguration(builder.Configuration, builder.Environment);
var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, "language-worker.json"));
var settings = LispWorkerSettings.FromConfiguration(builder.Configuration);
ValidateRuntimeAssets(settings);
var referenceSets = new LispReferenceSetProvider(settings.ReferenceSets, builder.Environment.IsProduction() || builder.Configuration.GetValue("ReferenceSetAttestation:Required", false));
var identity = new ServiceIdentity(manifest.WorkerId, ServiceKind.ToolchainWorker, settings.Identity.ReleaseId, ProtocolVersion.WorkerV1, manifest.Capabilities, "ready");
var hostMetadata = LanguageWorkerHostMetadata.Create(identity.Id, settings.Identity.WorkerImageId, referenceSets.Attestations);

builder.AddSharpLabNextObservability(identity.Id, identity.ReleaseId);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(referenceSets);
builder.Services.AddSingleton(manifest);
builder.Services.AddHttpClient("lisp-compiler-sandbox", client =>
{
    client.BaseAddress = settings.CompilerSandbox.BaseAddress;
    client.Timeout = Timeout.InfiniteTimeSpan;
    internalServiceAuthentication.ConfigureClient(client);
});
builder.Services.AddSingleton<ICompilerProcessRunner>(services => new CompilerSandboxProcessRunner(services.GetRequiredService<IHttpClientFactory>().CreateClient("lisp-compiler-sandbox"), settings.BuildProcess, settings.CompilerSandbox.Id, LispCompilerChild.ChildArgument));
builder.Services.AddSharpLabNextLanguageWorker<LispBuildService>(identity, manifest, hostMetadata);

var app = builder.Build();
app.MapSharpLabNextLanguageWorker(mapLanguageSessions: false);
app.Run();

static void ValidateRuntimeAssets(LispWorkerSettings settings)
{
    var windowsDirectory = Path.Combine(settings.DotclDirectory, LispToolchain.WindowsRuntimeDirectory);
    var required = new[] { Path.Combine(settings.DotclDirectory, LispToolchain.EntryAssembly), Path.Combine(settings.DotclDirectory, LispToolchain.RuntimeSupportAssemblyName), Path.Combine(settings.DotclDirectory, LispToolchain.RuntimeDependenciesName), Path.Combine(settings.DotclDirectory, LispToolchain.RuntimeConfigName), Path.Combine(settings.DotclDirectory, LispToolchain.LicenseName), settings.DotclRuntimePath, settings.DotclCorePath, Path.Combine(windowsDirectory, LispToolchain.EntryAssembly), Path.Combine(windowsDirectory, LispToolchain.RuntimeSupportAssemblyName), Path.Combine(windowsDirectory, LispToolchain.RuntimeDependenciesName), Path.Combine(windowsDirectory, LispToolchain.RuntimeConfigName), Path.Combine(windowsDirectory, LispToolchain.CoreName) };
    foreach (var path in required)
        if (!File.Exists(path))
            throw new InvalidOperationException($"The pinned DotCL runtime asset '{Path.GetFileName(path)}' is unavailable.");
}

public partial class Program;
