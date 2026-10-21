using System.Diagnostics;
using SharpLabNext.ArtifactStore.Client;
using SharpLabNext.Contracts;
using SharpLabNext.InternalServices;
using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.Observability;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.Roslyn;

public static class RoslynWorkerHost
{
    public static WebApplication Build(WebApplicationBuilder builder, bool configureObservability = true)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var internalServiceAuthentication = InternalServiceAuthenticationOptions.FromConfiguration(builder.Configuration, builder.Environment);
        WorkerConfiguration.AddCompilerPins(builder.Configuration);
        var settings = RoslynWorkerSettings.FromConfiguration(builder.Configuration, builder.Environment.ContentRootPath);
        if (!settings.BuildProcess.Enabled && !builder.Environment.IsDevelopment())
            throw new InvalidOperationException("Worker:BuildProcess:Enabled can only be false in Development.");
        // One image can serve several workers (Stable also runs roslyn-stable-netfx48), so the manifest is chosen by worker ID.
        var manifest = LanguageWorkerCapabilityManifestSerializer.Load(Path.Combine(AppContext.BaseDirectory, $"language-worker.{settings.Identity.ToolchainId}.json"));
        var identity = new ServiceIdentity(manifest.WorkerId, ServiceKind.ToolchainWorker, settings.Identity.ReleaseId, ProtocolVersion.WorkerV1, manifest.Capabilities, "ready");
        if (configureObservability)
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
        builder.Services.AddSingleton(new ReferenceSetProvider(settings.ReferenceSets));
        builder.Services.AddSingleton<CSharpBuildService>();
        builder.Services.AddSingleton<VisualBasicBuildService>();
        builder.Services.AddSingleton<RoslynBuildService>();
        builder.Services.AddSingleton<ICompilerProcessRunner>(new CompilerProcessRunner(settings.BuildProcess));
        builder.Services.AddSingleton<IRoslynBuildExecutor, RoslynBuildProcessExecutor>();
        builder.Services.AddSingleton<RoslynArtifactPublisher>();
        builder.Services.AddSingleton<CSharpExplainService>();
        builder.Services.AddSingleton<RoslynLanguageSessionManager>();
        builder.Services.AddSingleton<ILanguageWorkerHealthCheck, RoslynCompilerIdentityHealthCheck>();
        builder.Services.AddSingleton<ILanguageWorkerHealthCheck, RoslynReferenceSetHealthCheck>();
        builder.Services.AddHostedService<ReferenceSetWarmupService>();
        var compilerIdentity = new Dictionary<string, string>(StringComparer.Ordinal) { ["compilerVersion"] = CSharpBuildService.GetLoadedCompilerVersion() };
        if (CSharpBuildService.GetLoadedCompilerCommit() is { Length: > 0 } compilerCommit)
            compilerIdentity["compilerCommit"] = compilerCommit;
        builder.Services.AddSharpLabNextLanguageWorker<RoslynLanguageWorkerBuildService, RoslynLanguageWorkerSessionService>(identity, manifest, services => LanguageWorkerHostMetadata.Create(identity.Id, services.GetRequiredService<RoslynWorkerIdentity>().WorkerImageId, services.GetRequiredService<ReferenceSetProvider>().Installed, compilerIdentity));

        var app = builder.Build();
        app.MapSharpLabNextLanguageWorker();
        app.MapPost("/api/v1/explain", HandleExplainAsync);
        return app;
    }

    private static async Task<IResult> HandleExplainAsync(ExplainRequest request, CSharpExplainService explainService, HttpContext httpContext, ILoggerFactory loggerFactory)
    {
        try
        {
            var result = await explainService.ExecuteAsync(request, httpContext.RequestAborted);
            return Results.Ok(new WorkerExplainHttpResponse(request.RequestId, result));
        }
        catch (BuildRequestValidationException exception)
        {
            return Problem(httpContext, "invalid-argument", exception.Message, StatusCodes.Status400BadRequest);
        }
        catch (CompilerIdentityMismatchException exception)
        {
            return Problem(httpContext, "unavailable", exception.Message, StatusCodes.Status503ServiceUnavailable);
        }
        catch (BuildDeadlineExceededException exception)
        {
            return Problem(httpContext, "deadline-exceeded", exception.Message, StatusCodes.Status408RequestTimeout);
        }
        catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
        {
            return Problem(httpContext, "cancelled", "The explain request was cancelled.", 499);
        }
        catch (Exception exception)
        {
            WorkerLog.InternalBuildFailure(loggerFactory.CreateLogger("SharpLabNext.Worker.Roslyn"), exception, request.RequestId, Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier);
            return Problem(httpContext, "internal", "The Roslyn worker failed to explain the workspace.", StatusCodes.Status500InternalServerError);
        }
    }

    private static IResult Problem(HttpContext context, string code, string message, int statusCode)
    {
        var workerId = context.RequestServices.GetRequiredService<RoslynWorkerIdentity>().ToolchainId;
        return Results.Problem(
            statusCode: statusCode,
            title: code,
            detail: message,
            extensions: new Dictionary<string, object?>
            {
                ["Code"] = code,
                ["TraceId"] = Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier,
                ["WorkerId"] = workerId
            });
    }
}
