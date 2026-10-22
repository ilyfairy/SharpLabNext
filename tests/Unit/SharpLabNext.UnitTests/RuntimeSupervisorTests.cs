using System.Buffers.Binary;
using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharpLabNext.Artifacts.Contracts;
using SharpLabNext.ArtifactStore.Client;
using SharpLabNext.Catalog;
using SharpLabNext.Contracts;
using SharpLabNext.Operations;
using SharpLabNext.RuntimeProfile.Sdk;
using SharpLabNext.RuntimeProtocol;
using SharpLabNext.RuntimeSupervisor;

namespace SharpLabNext.UnitTests;

public sealed class RuntimeSupervisorTests
{
    private const string RuntimeMeasurementToken = "0123456789abcdef0123456789abcdef";
    private const string RuntimeTargetContainerId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string RuntimeMeasurementSidecarId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string RuntimeExecId = "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private const string RuntimeMeasurementHelperReference =
        "registry.example/sharplabnext/runtime-supervisor@sha256:" +
        "dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd";
    private const string RuntimeMeasurementHelperImageId = "sha256:eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
    private const string RuntimePreflightSourceRevision = "dddddddddddddddddddddddddddddddddddddddd";

    private static readonly JsonSerializerOptions RuntimeProfilePreflightJsonOptions =
        new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = false
        };

    [Fact]
    public void OptionsRequirePinnedProductionImages()
    {
        var options = ValidOptions();
        options.RequireDigestPinnedImages = true;

        var result = new RuntimeSupervisorOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures, failure => failure.Contains("digest-pinned", StringComparison.Ordinal));
    }

    [Fact]
    public void OptionsAcceptACompleteContentProfile()
    {
        var result = new RuntimeSupervisorOptionsValidator().Validate(null, ValidOptions());

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void ProfilesDirectoryLoadsEveryProfileAndItsPolicies()
    {
        var root = Path.Combine(Path.GetTempPath(), $"sharplabnext-runtime-profiles-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            foreach (var (id, policyId) in new[] { ("runtime-a", "policy-a"), ("runtime-b", "policy-b") })
                File.WriteAllText(Path.Combine(root, id + ".json"), JsonSerializer.Serialize(new RuntimeProfileOptions { Id = id, SecurityPolicies = [new RuntimeSecurityPolicyDefinition { Id = policyId }] }));

            var options = new RuntimeSupervisorOptions { ProfilesDirectory = root, Profiles = [new RuntimeProfileOptions { Id = "stale" }] };
            options.LoadProfilesFromDirectory();

            Assert.Equal(["runtime-a", "runtime-b"], options.Profiles.Select(static profile => profile.Id));
            Assert.Equal(["policy-a", "policy-b"], options.SecurityPolicies.Select(static policy => policy.Id));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RepositoryProfilesDirectoryContainsEverySelectableRuntime()
    {
        var root = FindRepositoryRoot();
        var options = new RuntimeSupervisorOptions { ProfilesDirectory = Path.Combine(root, "profiles", "runtimes") };

        options.LoadProfilesFromDirectory();

        var catalog = JsonSerializer.Deserialize<CatalogDocument>(File.ReadAllText(Path.Combine(root, "profiles", "catalog", "catalog.json")), RuntimeProfilePreflightJsonOptions)!;
        var selectable = catalog.Runtimes.Where(static runtime => runtime.Availability.IsSelectable).Select(static runtime => runtime.Id).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(selectable, options.Profiles.Select(static profile => profile.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ApplicationSettingsValidateWithRepositoryProfiles()
    {
        var root = FindRepositoryRoot();
        var configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "appsettings.json")).Build();
        var options = new RuntimeSupervisorOptions();

        configuration.GetSection(RuntimeSupervisorOptions.SectionName).Bind(options);
        Assert.Empty(options.Profiles);
        options.ProfilesDirectory = Path.Combine(root, "profiles", "runtimes");
        options.LoadProfilesFromDirectory();
        var result = new RuntimeSupervisorOptionsValidator().Validate(null, options);

        Assert.True(result.Succeeded, string.Join(Environment.NewLine, result.Failures ?? []));
        Assert.False(options.RequireDigestPinnedImages);
        Assert.True(options.SessionReuseEnabled);
        Assert.Equal(["dotcl-stable", "msvc-cppcli-netfx48"], options.CompilerSandboxes.Select(static sandbox => sandbox.Id));
        Assert.Equal((RuntimeContainerIsolationKinds.Wine, RuntimeContainerExecutionUsers.Root, "/opt/wine-dotnet"), (options.CompilerSandboxes[1].IsolationKind, options.CompilerSandboxes[1].ExecutionUser, options.CompilerSandboxes[1].WinePrefixPath));
        var compilerSandbox = options.CompilerSandboxes[0];
        Assert.Equal("sharplabnext/worker-dotcl-stable:content", compilerSandbox.Image);
        Assert.Equal(compilerSandbox.Image, compilerSandbox.ExpectedImageId);
        Assert.Equal(["--sharplabnext-lisp-compiler-child", "/workspace/request.json"], compilerSandbox.Command);
        Assert.Equal(2, compilerSandbox.MaximumConcurrentJobs);
        Assert.Equal(512L * 1024 * 1024, compilerSandbox.MemoryBytes);
        Assert.All(options.Profiles, static profile =>
        {
            Assert.Equal(profile.Image, profile.RuntimeImageId);
            Assert.Equal(profile.AcceptedArtifactFormats.Distinct(StringComparer.Ordinal), profile.AcceptedArtifactFormats);
            Assert.Equal(profile.Capabilities.Distinct(StringComparer.Ordinal), profile.Capabilities);
            Assert.Equal(profile.AllowedSecurityPolicyIds.Distinct(StringComparer.Ordinal), profile.AllowedSecurityPolicyIds);
        });
    }

    [Fact]
    public async Task CompilerSandboxUsesOneShotNetworklessContainerAndCleansEveryResource()
    {
        var response = Encoding.UTF8.GetBytes("{\"SchemaVersion\":1,\"Result\":{\"Value\":42},\"Failure\":null}");
        var docker = new SessionDockerClient { ContainerLogBytes = response };
        var options = ValidOptions();
        options.CompilerSandboxes = [new CompilerSandboxOptions { Id = "dotcl-stable", Image = "sharplabnext/worker-dotcl-stable:content", ExpectedImageId = "sharplabnext/worker-dotcl-stable:content", Command = ["--sharplabnext-lisp-compiler-child", "/workspace/request.json"] }];
        var identity = new ServiceIdentity("runtime-supervisor", ServiceKind.RuntimeSupervisor, "content", ProtocolVersion.WorkerV1, [], "ready");
        using var executor = new CompilerSandboxExecutor(docker, Options.Create(options), identity);
        var request = Encoding.UTF8.GetBytes("{\"SchemaVersion\":1,\"Request\":{}}");
        var actual = await executor.ExecuteAsync("dotcl-stable", new MemoryStream(request, writable: false), request.Length, TestContext.Current.CancellationToken);
        Assert.Equal(response, actual);
        var spec = Assert.Single(docker.CreatedSpecs);
        Assert.Equal("sharplabnext/worker-dotcl-stable:content", spec.Image);
        Assert.Equal(options.CompilerSandboxes[0].Command, spec.Command);
        Assert.Equal(RuntimeContainerIsolationKind.Standard, spec.IsolationKind);
        Assert.Equal(512L * 1024 * 1024, spec.SecurityPolicy.MemoryBytes);
        Assert.Contains("request.json", Assert.Single(docker.UploadedArchives), StringComparison.Ordinal);
        Assert.Contains("materializer-1", docker.RemovedContainers);
        Assert.Contains("runtime-1", docker.RemovedContainers);
        Assert.Contains("workspace-1", docker.RemovedVolumes);
    }

    [Fact]
    public async Task WineCompilerSandboxRunsAgainstItsPrefixWithARequestItsUserCanRead()
    {
        var docker = new SessionDockerClient { ContainerLogBytes = "{}"u8.ToArray() };
        var options = ValidOptions();
        options.CompilerSandboxes = [new CompilerSandboxOptions { Id = "msvc-cppcli-netfx48", Image = "sharplabnext/worker-msvc-cppcli-netfx48:content", ExpectedImageId = "sharplabnext/worker-msvc-cppcli-netfx48:content", Command = ["--sharplabnext-cppcli-compiler-child", "/workspace/request.json"], IsolationKind = RuntimeContainerIsolationKinds.Wine, ExecutionUser = RuntimeContainerExecutionUsers.Root, WinePrefixPath = "/opt/wine-dotnet" }];
        Assert.Empty(CompilerSandboxOptions.Validate(options.CompilerSandboxes[0], requireDigestPinnedImages: false));
        var identity = new ServiceIdentity("runtime-supervisor", ServiceKind.RuntimeSupervisor, "content", ProtocolVersion.WorkerV1, [], "ready");
        using var executor = new CompilerSandboxExecutor(docker, Options.Create(options), identity);

        await executor.ExecuteAsync("msvc-cppcli-netfx48", new MemoryStream("{}"u8.ToArray(), writable: false), 2, TestContext.Current.CancellationToken);

        var spec = Assert.Single(docker.CreatedSpecs);
        Assert.Equal(RuntimeContainerIsolationKind.WineRoot, spec.IsolationKind);
        Assert.Equal("/opt/wine-dotnet", spec.WinePrefixPath);
        // Without capabilities, root cannot read a request file owned by the standard job user.
        using var archive = new TarReader(new MemoryStream(Encoding.UTF8.GetBytes(Assert.Single(docker.UploadedArchives))));
        Assert.Equal(0, archive.GetNextEntry()!.Uid);
        options.CompilerSandboxes[0].WinePrefixPath = null;
        Assert.Contains(CompilerSandboxOptions.Validate(options.CompilerSandboxes[0], requireDigestPinnedImages: false), failure => failure.Contains("Wine prefix", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompilerSandboxCleansEveryResourceWhenTheCompilerFails()
    {
        var docker = new SessionDockerClient { ContainerLogBytes = "failure"u8.ToArray(), NextWaitContainerExit = new RuntimeContainerExit(1, false, "compiler failed") };
        var options = ValidOptions();
        options.CompilerSandboxes = [new CompilerSandboxOptions { Id = "dotcl-stable", Image = "sharplabnext/worker-dotcl-stable:content", ExpectedImageId = "sharplabnext/worker-dotcl-stable:content", Command = ["--sharplabnext-lisp-compiler-child", "/workspace/request.json"] }];
        var identity = new ServiceIdentity("runtime-supervisor", ServiceKind.RuntimeSupervisor, "content", ProtocolVersion.WorkerV1, [], "ready");
        using var executor = new CompilerSandboxExecutor(docker, Options.Create(options), identity);
        var exception = await Assert.ThrowsAsync<CompilerSandboxException>(() => executor.ExecuteAsync("dotcl-stable", new MemoryStream("request"u8.ToArray(), writable: false), 7, TestContext.Current.CancellationToken));
        Assert.Equal("compiler-sandbox-process-failed", exception.Code);
        Assert.Contains("materializer-1", docker.RemovedContainers);
        Assert.Contains("runtime-1", docker.RemovedContainers);
        Assert.Contains("workspace-1", docker.RemovedVolumes);
    }

    [Fact]
    public void OptionsAcceptAnImmutableOfflineImageId()
    {
        var options = ValidOptions();
        var imageId = $"sha256:{new string('a', 64)}";
        options.RequireDigestPinnedImages = true;
        options.Profiles[0].Image = imageId;
        options.Profiles[0].RuntimeImageId = imageId;

        var result = new RuntimeSupervisorOptionsValidator().Validate(null, options);

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void CoreClrRunEnvironmentPassesOnlyTheProfileRuntimeLauncherContract()
    {
        var profile = Assert.Single(ValidOptions().Profiles);
        profile.RuntimeLaunchers = [TestRuntimeLauncher(entry: "runtime.dll", workingDirectory: null)];
        var manifest = LauncherManifest();
        var descriptor = new ArtifactBundleDescriptor(manifest, []);

        var environment = RuntimeJobExecutor.CreateRunEnvironment(profile, RunInstrumentation.None, descriptor);

        Assert.Equal(TestLauncherId, environment["SHARPLABNEXT_RUNTIME_LAUNCHER"]);
        Assert.Equal("runtime.dll", environment["SHARPLABNEXT_RUNTIME_LAUNCH_ENTRY"]);
        Assert.Equal("2", environment["SHARPLABNEXT_RUNTIME_LAUNCH_ARGC"]);
        Assert.Equal("--image", environment["SHARPLABNEXT_RUNTIME_LAUNCH_ARG_0"]);
        Assert.Equal("{file:program.image}", environment["SHARPLABNEXT_RUNTIME_LAUNCH_ARG_1"]);
        Assert.DoesNotContain("SHARPLABNEXT_RUNTIME_LAUNCH_WORKDIR", environment);
        Assert.Equal(profile.Operations!.Run!.Command.Executable, environment["SHARPLABNEXT_DOTNET_HOST"]);
        ArtifactManifest[] invalid =
        [
            manifest with { Metadata = new Dictionary<string, string>(StringComparer.Ordinal) { [ArtifactRuntimeLaunchers.MetadataKey] = "other-launcher-v1" } },
            manifest with { Metadata = new Dictionary<string, string>(StringComparer.Ordinal) },
            manifest with { MetadataFeatureTags = [] },
            manifest with { MetadataFeatureTags = [.. manifest.MetadataFeatureTags, ArtifactRuntimeLaunchers.Tag("other-launcher-v1")] },
            manifest with { Files = manifest.Files.Where(static file => file.Path != "program.image").ToArray() },
            manifest with { EntryAssembly = "bin/runtime.dll" }
        ];
        foreach (var candidate in invalid)
        {
            var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.CreateRunEnvironment(profile, RunInstrumentation.None, descriptor with { Manifest = candidate }));
            Assert.Equal("incompatible-runtime-launcher", exception.Code);
        }
    }

    [Fact]
    public void WineRunEnvironmentUsesTheWineRuntimeLauncherOfTheProfile()
    {
        var profile = Assert.Single(ValidOptions().Profiles);
        profile.Container = new RuntimeContainerDefinition { IsolationKind = RuntimeContainerIsolationKinds.Wine, EnvironmentKind = RuntimeContainerEnvironmentKinds.Wine, ExecutionUser = RuntimeContainerExecutionUsers.NonRoot, WinePrefixPath = "/opt/wine-dotnet" };
        profile.RuntimeLaunchers = [TestRuntimeLauncher(entry: "win/runtime.dll", workingDirectory: "win")];
        var manifest = LauncherManifest();

        var environment = RuntimeJobExecutor.CreateRunEnvironment(profile, RunInstrumentation.None, new ArtifactBundleDescriptor(manifest, []));

        Assert.Equal(TestLauncherId, environment["SHARPLABNEXT_RUNTIME_LAUNCHER"]);
        Assert.Equal("win/runtime.dll", environment["SHARPLABNEXT_RUNTIME_LAUNCH_ENTRY"]);
        Assert.Equal("win", environment["SHARPLABNEXT_RUNTIME_LAUNCH_WORKDIR"]);
        Assert.DoesNotContain("SHARPLABNEXT_DOTNET_HOST", environment);
        Assert.Equal(@"Z:\workspace\.sharplabnext\stdin.txt", environment["SHARPLABNEXT_STDIN_PATH"]);
        profile.RuntimeLaunchers = [];
        var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.CreateRunEnvironment(profile, RunInstrumentation.None, new ArtifactBundleDescriptor(manifest, [])));
        Assert.Equal("incompatible-runtime-launcher", exception.Code);
    }

    [Fact]
    public void OptionsRejectFloatingLatestEvenForContentProfile()
    {
        var options = ValidOptions();
        options.Profiles[0].Image = "sharplabnext/runtime:latest";

        var result = new RuntimeSupervisorOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures, failure => failure.Contains("floating latest", StringComparison.Ordinal));
    }

    [Fact]
    public void ManagedDockerResourcesCarryAuditableLifecycleLabels()
    {
        const string traceParent = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01";
        var labels = DockerEngineClient.CreateManagedLabels("com.sharplabnext.runtime-job", "true", "operation-1", "release-1", "candidate-scope-1", materializer: true, traceParent: traceParent);

        Assert.Equal("true", labels["com.sharplabnext.runtime-job"]);
        Assert.Equal("operation-1", labels["com.sharplabnext.job-id"]);
        Assert.Equal("operation-1", labels["com.sharplabnext.operation-id"]);
        Assert.Equal("release-1", labels["com.sharplabnext.release-id"]);
        Assert.Equal("candidate-scope-1", labels["com.sharplabnext.resource-scope"]);
        Assert.Equal("true", labels["com.sharplabnext.materializer"]);
        Assert.Equal(traceParent, labels["com.sharplabnext.traceparent"]);
        Assert.True(DateTimeOffset.TryParse(labels["com.sharplabnext.created-at"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out _));
    }

    [Fact]
    public void RuntimeJobCapturesOnlyW3CTraceContext()
    {
        using var activity = new Activity("runtime-job").SetIdFormat(ActivityIdFormat.W3C).Start();

        Assert.Equal(activity.Id, RuntimeJobExecutor.CaptureTraceParent());
        Assert.Throws<ArgumentException>(() => DockerEngineClient.CreateManagedLabels("com.sharplabnext.runtime-job", "true", "operation-1", "release-1", "candidate-scope-1", traceParent: "invalid"));
    }

    [Fact]
    public async Task RuntimeContainerUsesBoundedLocalDiagnosticLogs()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        var policy = new RuntimeSecurityPolicyOptions();
        var spec = new RuntimeContainerSpec("runtime-test", "operation-1", "release-1", "runtime-image:test", ["/runtime/entrypoint"], new Dictionary<string, string>(StringComparer.Ordinal), policy, "com.sharplabnext.runtime-job", "candidate-scope-1", "workspace-1");

        var containerId = await docker.CreateContainerAsync(spec, TestContext.Current.CancellationToken);

        Assert.Equal(RecordingDockerHandler.ContainerId, containerId);
        var createRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Post && request.Path.StartsWith("/v1.47/containers/create?", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(createRequest.Body!);
        var logConfig = body.RootElement.GetProperty("HostConfig").GetProperty("LogConfig");
        Assert.Equal("local", logConfig.GetProperty("Type").GetString());
        Assert.Equal("4m", logConfig.GetProperty("Config").GetProperty("max-size").GetString());
        Assert.Equal("1", logConfig.GetProperty("Config").GetProperty("max-file").GetString());
        Assert.Equal("false", logConfig.GetProperty("Config").GetProperty("compress").GetString());
        Assert.Equal("1654:1654", body.RootElement.GetProperty("User").GetString());
        Assert.Contains("noexec", body.RootElement.GetProperty("HostConfig").GetProperty("Tmpfs").GetProperty("/tmp").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimeContainerLiveOutputUsesPreStartAttachWithoutRetainedLogs()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);

        await using var output = await docker.AttachContainerOutputAsync(RecordingDockerHandler.ContainerId, TestContext.Current.CancellationToken);
        using var copy = new MemoryStream();
        await output.CopyToAsync(copy, TestContext.Current.CancellationToken);

        Assert.Equal("runtime output"u8.ToArray(), copy.ToArray());
        Assert.Contains(handler.Requests, request => request.Method == HttpMethod.Post && request.Path == $"/v1.47/containers/{RecordingDockerHandler.ContainerId}/attach?logs=false&stream=true&stdin=false&stdout=true&stderr=true");
    }

    [Fact]
    public async Task RuntimeContainerKeepsArtifactWorkspaceReadOnlyAndNeverMountsMeasurementControl()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        var spec = new RuntimeContainerSpec("runtime-measured-test", "operation-1", "release-1", "runtime-image:test", ["/runtime/entrypoint"], new Dictionary<string, string>(StringComparer.Ordinal), new RuntimeSecurityPolicyOptions(), "com.sharplabnext.runtime-job", "candidate-scope-1", "workspace-1", Entrypoint: ["/bin/sh", "-c"]);

        await docker.CreateContainerAsync(spec, TestContext.Current.CancellationToken);

        var createRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Post && request.Path.StartsWith("/v1.47/containers/create?", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(createRequest.Body!);
        var mounts = body.RootElement.GetProperty("HostConfig").GetProperty("Mounts").EnumerateArray().ToArray();
        var workspace = Assert.Single(mounts);
        Assert.Equal("workspace-1", workspace.GetProperty("Source").GetString());
        Assert.Equal("/workspace", workspace.GetProperty("Target").GetString());
        Assert.True(workspace.GetProperty("ReadOnly").GetBoolean());
        Assert.Equal("/bin/sh", body.RootElement.GetProperty("Entrypoint")[0].GetString());
        Assert.Equal("-c", body.RootElement.GetProperty("Entrypoint")[1].GetString());
        Assert.True(body.RootElement.GetProperty("OpenStdin").GetBoolean());
        Assert.DoesNotContain(mounts, static mount => mount.GetProperty("Target").GetString() == "/measurement");
    }

    [Fact]
    public async Task RuntimeMeasurementSidecarUsesPrivatePidHostCgroupNamespaceAndExactTargetBind()
    {
        using var handler = new RecordingDockerHandler();
        handler.CreateContainerIds.Enqueue(RuntimeMeasurementSidecarId);
        using var docker = CreateDockerClient(handler);

        var sidecarId = await docker.CreateRuntimeMeasurementSidecarAsync(new RuntimeMeasurementSidecarSpec("operation-1", "release-1", $"sha256:{new string('f', 64)}", RuntimeTargetContainerId, 4242, RuntimeMeasurementToken, "sln-measure-0123456789abcdef0123456789abcdef", "com.sharplabnext.runtime-job", "candidate-scope-1"), TestContext.Current.CancellationToken);

        Assert.Equal(RuntimeMeasurementSidecarId, sidecarId);
        var request = Assert.Single(handler.Requests, static value => value.Method == HttpMethod.Post && value.Path.StartsWith("/v1.47/containers/create?name=sln-measurement-", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal(["/usr/local/bin/sharplabnext-runtime-measurement"], body.RootElement.GetProperty("Entrypoint").EnumerateArray().Select(static value => value.GetString()!).ToArray());
        Assert.Equal([RuntimeMeasurementToken, RuntimeTargetContainerId], body.RootElement.GetProperty("Cmd").EnumerateArray().Select(static value => value.GetString()!).ToArray());
        Assert.Equal("1654:1654", body.RootElement.GetProperty("User").GetString());
        var host = body.RootElement.GetProperty("HostConfig");
        Assert.Equal("none", host.GetProperty("NetworkMode").GetString());
        Assert.Equal("host", host.GetProperty("CgroupnsMode").GetString());
        Assert.False(host.TryGetProperty("PidMode", out _));
        Assert.True(body.RootElement.GetProperty("NetworkDisabled").GetBoolean());
        Assert.True(host.GetProperty("ReadonlyRootfs").GetBoolean());
        Assert.Equal("ALL", Assert.Single(host.GetProperty("CapDrop").EnumerateArray()).GetString());
        var mounts = host.GetProperty("Mounts").EnumerateArray().ToArray();
        Assert.Equal(2, mounts.Length);
        var control = Assert.Single(mounts, static mount => mount.GetProperty("Target").GetString() == "/measurement");
        Assert.Equal("sln-measure-0123456789abcdef0123456789abcdef", control.GetProperty("Source").GetString());
        Assert.False(control.GetProperty("ReadOnly").GetBoolean());
        var cgroup = Assert.Single(mounts, static mount => mount.GetProperty("Target").GetString() == "/run/sharplabnext-target-cgroup");
        Assert.Equal("/proc/4242/cgroup", cgroup.GetProperty("Source").GetString());
        Assert.True(cgroup.GetProperty("ReadOnly").GetBoolean());
        Assert.Equal(RuntimeTargetContainerId, body.RootElement.GetProperty("Labels").GetProperty("com.sharplabnext.target-container-id").GetString());
    }

    [Fact]
    public async Task RuntimeMeasurementExecUsesEntrypointCommandIdentityAndMultiplexedFrames()
    {
        using var handler = new RecordingDockerHandler();
        handler.ExecStartResponses.Enqueue(CreateDockerMultiplexedFrame(1, "stdout"u8.ToArray()));
        using var docker = CreateDockerClient(handler);

        var execId = await docker.CreateContainerExecAsync(
            RuntimeTargetContainerId,
            new RuntimeExecSpec(
                ["/opt/sharplabnext/runtime-entrypoint.sh", "/usr/share/dotnet/dotnet", "probe"],
                "1654:1654",
                "/workspace",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["SHARPLABNEXT_WINE_CLEANUP"] = "1"
                }),
            TestContext.Current.CancellationToken);
        await using var stream = await docker.StartContainerExecAsync(execId, TestContext.Current.CancellationToken);
        using var output = new MemoryStream();
        await stream.CopyToAsync(output, TestContext.Current.CancellationToken);
        var inspection = await docker.InspectContainerExecAsync(execId, TestContext.Current.CancellationToken);

        Assert.Equal(RuntimeExecId, execId);
        Assert.Equal("stdout"u8.ToArray(), output.ToArray());
        Assert.False(inspection.Running);
        Assert.Equal(0, inspection.ExitCode);
        var create = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Post && request.Path.EndsWith("/exec", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(create.Body!);
        Assert.Equal("1654:1654", body.RootElement.GetProperty("User").GetString());
        Assert.Equal("/workspace", body.RootElement.GetProperty("WorkingDir").GetString());
        Assert.True(body.RootElement.GetProperty("AttachStdout").GetBoolean());
        Assert.True(body.RootElement.GetProperty("AttachStderr").GetBoolean());
        Assert.Equal(["SHARPLABNEXT_WINE_CLEANUP=1"], body.RootElement.GetProperty("Env").EnumerateArray().Select(static value => value.GetString()!).ToArray());
        Assert.Equal(["/opt/sharplabnext/runtime-entrypoint.sh", "/usr/share/dotnet/dotnet", "probe"], body.RootElement.GetProperty("Cmd").EnumerateArray().Select(static value => value.GetString()!).ToArray());
        Assert.Contains(handler.Requests, request => request.Method == HttpMethod.Post && request.Path == $"/v1.47/exec/{RuntimeExecId}/start");
        Assert.Contains(handler.Requests, request => request.Method == HttpMethod.Get && request.Path == $"/v1.47/exec/{RuntimeExecId}/json");
    }

    [Theory]
    [InlineData(RuntimeMeasurementSignalKind.Capture, "capture")]
    [InlineData(RuntimeMeasurementSignalKind.Finish, "finish")]
    public async Task RuntimeMeasurementSignalUploadsAtomicTemporaryCanonicalTar(RuntimeMeasurementSignalKind signalKind, string signalName)
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);

        await docker.UploadRuntimeMeasurementSignalAsync(RuntimeMeasurementSidecarId, RuntimeMeasurementToken, RuntimeTargetContainerId, signalKind, TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal($"/v1.47/containers/{RuntimeMeasurementSidecarId}/archive?path=%2Fmeasurement&copyUIDGID=true", request.Path);
        Assert.NotNull(request.BodyBytes);
        var entry = await ReadSingleTarEntryAsync(request.BodyBytes!, TestContext.Current.CancellationToken);
        Assert.Equal($"{signalName}-{RuntimeMeasurementToken}.upload", entry.Name);
        Assert.Equal($"sharplabnext-runtime-measurement-signal-v1\n{RuntimeMeasurementToken}\n{RuntimeTargetContainerId}\n{signalName}\n", Encoding.ASCII.GetString(entry.Payload));
        Assert.Equal(1654, entry.Uid);
        Assert.Equal(1654, entry.Gid);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, entry.Mode);
    }

    [Fact]
    public async Task ManagedResourceListingBindsManagementLabelAndResourceScopeTogether()
    {
        using var handler = new RecordingDockerHandler { ManagedContainersPayload = $"[{{\"Id\":\"{RuntimeTargetContainerId}\",\"State\":\"running\"}}]", ManagedVolumesPayload = "{\"Volumes\":[{\"Name\":\"sln-measure-0123456789abcdef0123456789abcdef\"}]}" };
        using var docker = CreateDockerClient(handler);

        var containers = await docker.ListManagedContainersAsync("com.sharplabnext.runtime-job", "scope-a", TestContext.Current.CancellationToken);
        var volumes = await docker.ListManagedWorkspaceVolumesAsync("com.sharplabnext.runtime-job", "scope-a", TestContext.Current.CancellationToken);

        Assert.Single(containers);
        Assert.Equal(RuntimeTargetContainerId, containers[0].Id);
        Assert.Single(volumes);
        Assert.Equal("sln-measure-0123456789abcdef0123456789abcdef", volumes[0].Name);
        var containerRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Get && request.Path.StartsWith("/v1.47/containers/json?", StringComparison.Ordinal));
        var volumeRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Get && request.Path.StartsWith("/v1.47/volumes?", StringComparison.Ordinal));
        Assert.Contains("com.sharplabnext.runtime-job%3Dtrue", containerRequest.Path, StringComparison.Ordinal);
        Assert.Contains("com.sharplabnext.resource-scope%3Dscope-a", containerRequest.Path, StringComparison.Ordinal);
        Assert.Contains("com.sharplabnext.runtime-job%3Dworkspace", volumeRequest.Path, StringComparison.Ordinal);
        Assert.Contains("com.sharplabnext.resource-scope%3Dscope-a", volumeRequest.Path, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WineRuntimeContainerUsesFixedRootReadOnlyNetworklessSandbox()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        var spec = new RuntimeContainerSpec(
            "wine-runtime-test",
            "operation-1",
            "release-1",
            "wine-runtime-image:test",
            ["dotnet", "/opt/sharplabnext/SharpLabNext.WineRunner.dll", "wine", "/workspace/Program.exe"],
            new Dictionary<string, string>(StringComparer.Ordinal),
            new RuntimeSecurityPolicyOptions(),
            "com.sharplabnext.runtime-job",
            "candidate-scope-1",
            "workspace-1",
            IsolationKind: RuntimeContainerIsolationKind.WineRoot,
            WinePrefixPath: "/opt/wine-dotnet");

        await docker.CreateContainerAsync(spec, TestContext.Current.CancellationToken);

        var createRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Post && request.Path.StartsWith("/v1.47/containers/create?", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(createRequest.Body!);
        var root = body.RootElement;
        var host = root.GetProperty("HostConfig");
        Assert.Equal("0:0", root.GetProperty("User").GetString());
        Assert.True(root.GetProperty("NetworkDisabled").GetBoolean());
        Assert.Equal("none", host.GetProperty("NetworkMode").GetString());
        Assert.True(host.GetProperty("ReadonlyRootfs").GetBoolean());
        Assert.False(host.GetProperty("Privileged").GetBoolean());
        Assert.Equal("ALL", Assert.Single(host.GetProperty("CapDrop").EnumerateArray()).GetString());
        Assert.Contains(host.GetProperty("SecurityOpt").EnumerateArray(), static value => value.GetString() == "no-new-privileges:true");
        var nofile = Assert.Single(host.GetProperty("Ulimits").EnumerateArray(), static value => value.GetProperty("Name").GetString() == "nofile");
        Assert.Equal(512, nofile.GetProperty("Soft").GetInt64());
        Assert.Equal(512, nofile.GetProperty("Hard").GetInt64());
        var tmpfs = host.GetProperty("Tmpfs");
        Assert.Equal(2, tmpfs.EnumerateObject().Count());
        Assert.Equal("rw,exec,nosuid,nodev,size=64m", tmpfs.GetProperty("/tmp").GetString());
        Assert.Equal("rw,exec,nosuid,nodev,size=256m", tmpfs.GetProperty("/opt/wine-dotnet/drive_c/users/root/Temp").GetString());
        var workspace = Assert.Single(host.GetProperty("Mounts").EnumerateArray());
        Assert.Equal("/workspace", workspace.GetProperty("Target").GetString());
        Assert.True(workspace.GetProperty("ReadOnly").GetBoolean());
    }

    [Fact]
    public async Task WineCoreClrContainerUsesNonRootUserAndControlledSharedTemporaryDirectory()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        var policy = new RuntimeSecurityPolicyOptions { TmpfsBytes = 48 * 1024 * 1024 };
        var spec = new RuntimeContainerSpec(
            "wine-coreclr-runtime-test",
            "operation-1",
            "release-1",
            "wine-runtime-image:test",
            ["/usr/lib/wine/wine64", @"Z:\opt\wine-dotnet\drive_c\dotnet\dotnet.exe"],
            new Dictionary<string, string>(StringComparer.Ordinal),
            policy,
            "com.sharplabnext.runtime-job",
            "candidate-scope-1",
            "workspace-1",
            IsolationKind: RuntimeContainerIsolationKind.WineNonRoot,
            WinePrefixPath: "/opt/wine-dotnet");

        await docker.CreateContainerAsync(spec, TestContext.Current.CancellationToken);

        var createRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Post && request.Path.StartsWith("/v1.47/containers/create?", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(createRequest.Body!);
        var root = body.RootElement;
        Assert.Equal("1654:1654", root.GetProperty("User").GetString());
        var host = root.GetProperty("HostConfig");
        var tmpfs = host.GetProperty("Tmpfs");
        Assert.Single(tmpfs.EnumerateObject());
        Assert.Equal("rw,exec,nosuid,nodev,size=50331648,uid=0,gid=0,mode=1777", tmpfs.GetProperty("/tmp").GetString());
        Assert.False(tmpfs.TryGetProperty("/opt/wine-dotnet/drive_c/users/root/Temp", out _));
        var nofile = Assert.Single(host.GetProperty("Ulimits").EnumerateArray(), static value => value.GetProperty("Name").GetString() == "nofile");
        Assert.Equal(512, nofile.GetProperty("Soft").GetInt64());
        Assert.Equal(512, nofile.GetProperty("Hard").GetInt64());
    }

    [Fact]
    public void ProfileIsolationResolutionUsesOnlyExplicitSupportedCombinations()
    {
        var profile = Assert.Single(ValidOptions().Profiles);
        Assert.Equal(RuntimeContainerIsolationKind.Standard, RuntimeJobExecutor.ResolveIsolationKind(profile));

        profile.Container = new RuntimeContainerDefinition { IsolationKind = RuntimeContainerIsolationKinds.Wine, EnvironmentKind = RuntimeContainerEnvironmentKinds.Wine, ExecutionUser = RuntimeContainerExecutionUsers.NonRoot, WinePrefixPath = "/opt/wine-dotnet" };
        Assert.Equal(RuntimeContainerIsolationKind.WineNonRoot, RuntimeJobExecutor.ResolveIsolationKind(profile));

        profile.Container.ExecutionUser = RuntimeContainerExecutionUsers.Root;
        Assert.Equal(RuntimeContainerIsolationKind.WineRoot, RuntimeJobExecutor.ResolveIsolationKind(profile));

        profile.Container.IsolationKind = RuntimeContainerIsolationKinds.Standard;
        Assert.Throws<InvalidOperationException>(() => RuntimeJobExecutor.ResolveIsolationKind(profile));
        profile.Container.ExecutionUser = "1000:1000";
        Assert.Throws<InvalidOperationException>(() => RuntimeJobExecutor.ResolveIsolationKind(profile));
    }

    [Fact]
    public void WineRuntimeProfileResolvesRootIsolationAndRejectsJitCapability()
    {
        var profile = WineRuntimeProfile();

        Assert.Equal(RuntimeContainerIsolationKind.WineRoot, RuntimeJobExecutor.ResolveIsolationKind(profile));
        var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCapability(profile, "jit-asm"));
        Assert.Equal("runtime-capability-not-supported", exception.Code);
        Assert.False(exception.Retryable);
    }

    [Fact]
    public async Task JSharpRuntimeContainerUsesDedicatedPrefixTmpfsAndWineOpenFileLimit()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        var spec = new RuntimeContainerSpec(
            "jsharp-runtime-test",
            "operation-jsharp",
            "release-1",
            "jsharp-runtime-image:test",
            ["dotnet", "/opt/sharplabnext/SharpLabNext.WineRunner.dll", "wine", "/workspace/Program.exe"],
            new Dictionary<string, string>(StringComparer.Ordinal),
            new RuntimeSecurityPolicyOptions(),
            "com.sharplabnext.runtime-job",
            "candidate-scope-1",
            "workspace-1",
            IsolationKind: RuntimeContainerIsolationKind.WineRoot,
            WinePrefixPath: "/opt/wine-jsharp20");

        await docker.CreateContainerAsync(spec, TestContext.Current.CancellationToken);

        var createRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Post && request.Path.StartsWith("/v1.47/containers/create?", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(createRequest.Body!);
        var root = body.RootElement;
        var host = root.GetProperty("HostConfig");
        Assert.Equal("0:0", root.GetProperty("User").GetString());
        var nofile = Assert.Single(host.GetProperty("Ulimits").EnumerateArray(), static value => value.GetProperty("Name").GetString() == "nofile");
        Assert.Equal(512, nofile.GetProperty("Soft").GetInt64());
        Assert.Equal(512, nofile.GetProperty("Hard").GetInt64());
        var tmpfs = host.GetProperty("Tmpfs");
        Assert.Equal(2, tmpfs.EnumerateObject().Count());
        Assert.Equal("rw,exec,nosuid,nodev,size=256m", tmpfs.GetProperty("/opt/wine-jsharp20/drive_c/users/root/Temp").GetString());
        Assert.False(tmpfs.TryGetProperty("/opt/wine-dotnet/drive_c/users/root/Temp", out _));
    }

    [Fact]
    public void JSharpRuntimeProfileUsesDedicatedIsolationPrefixAndRunEnvironment()
    {
        var profile = JSharpWineRuntimeProfile();

        Assert.Equal(RuntimeContainerIsolationKind.WineRoot, RuntimeJobExecutor.ResolveIsolationKind(profile));
        var environment = RuntimeJobExecutor.CreateRunEnvironment(profile, RunInstrumentation.None);
        Assert.Equal("/opt/wine-jsharp20", environment["WINEPREFIX"]);
        Assert.Equal("win64", environment["WINEARCH"]);
        Assert.Equal("-all", environment["WINEDEBUG"]);
        Assert.Equal(@"Z:\tmp", environment["SHARPLABNEXT_CAPTURE_DIRECTORY"]);
        var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCapability(profile, "jit-asm"));
        Assert.Equal("runtime-capability-not-supported", exception.Code);
    }

    [Fact]
    public void DedicatedJSharpRuntimeAcceptsOnlyArtifactsThatRequireIt()
    {
        var profile = JSharpWineRuntimeProfile();
        var manifest = JSharpManifest();

        RuntimeJobExecutor.ValidateCompatibility(manifest, profile);

        var x86 = manifest with { RuntimeRequirement = manifest.RuntimeRequirement with { Architecture = "x86" } };
        Assert.Equal("incompatible-architecture", Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(x86, profile)).Code);

        var net48Substitution = manifest with { ReferenceSetId = "netfx48-managed-ref", TargetFramework = "net48", RuntimeRequirement = manifest.RuntimeRequirement with { Frameworks = [new FrameworkRequirement(".NETFramework", "4.8")], RequiredRuntimeFeatureTags = ["runtime.netfx48-wine"] } };
        Assert.Equal("incompatible-framework", Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(net48Substitution, profile)).Code);

        // An ordinary CLR 2.0 artifact must not run in the dedicated prefix, even though its framework matches.
        var ordinaryClr2 = manifest with { ReferenceSetId = "netfx20-managed-ref", RuntimeRequirement = manifest.RuntimeRequirement with { RequiredRuntimeFeatureTags = [] } };
        Assert.Equal("incompatible-feature-tags", Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(ordinaryClr2, profile)).Code);
    }

    [Fact]
    public void JSharpAndNetFx48RuntimeProfilesCannotSubstituteForEachOther()
    {
        var jsharpManifest = JSharpManifest();
        Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(jsharpManifest, WineRuntimeProfile()));

        var net48Manifest = jsharpManifest with { Producer = jsharpManifest.Producer with { LanguageId = "csharp", ToolchainId = "roslyn-stable-netfx48" }, ReferenceSetId = "netfx48-managed-ref", TargetFramework = "net48", RuntimeRequirement = new ArtifactRuntimeRequirement("netfx-clr-wine", [new FrameworkRequirement(".NETFramework", "4.8")], "anycpu", ["runtime.netfx48-wine"]), EntryPoint = "Program.Main()" };
        Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(net48Manifest, JSharpWineRuntimeProfile()));
    }

    [Fact]
    public void OrdinaryClr2ManagedArtifactIsNotMisclassifiedAsJSharp()
    {
        var profile = WineNetFx20RuntimeProfile();
        var jsharp = JSharpManifest();
        var manifest = jsharp with { Producer = jsharp.Producer with { LanguageId = "csharp", ToolchainId = "roslyn-stable-netfx20" }, ReferenceSetId = "netfx20-managed-ref", RuntimeRequirement = jsharp.RuntimeRequirement with { RequiredRuntimeFeatureTags = [] }, EntryPoint = "SharpLabNext.RuntimeCapabilityProbe.Program.Main" };

        RuntimeJobExecutor.ValidateCompatibility(manifest, profile);
    }

    [Theory]
    [InlineData(BuildOutputKind.Auto)]
    [InlineData((BuildOutputKind)999)]
    public void RuntimeCompatibilityRejectsNonConcreteArtifactOutputKinds(BuildOutputKind outputKind)
    {
        var manifest = Manifest(metadata: null, derived: false) with { OutputKind = outputKind };

        var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(manifest, Assert.Single(ValidOptions().Profiles)));

        Assert.Equal("incompatible-artifact", exception.Code);
        Assert.Equal(WorkerErrorCategory.IncompatibleArtifact, exception.Category);
    }

    [Fact]
    public void RuntimeCompatibilityUsesExplicitFamilyAndFrameworkAllowlists()
    {
        var profile = Assert.Single(ValidOptions().Profiles);
        profile.AcceptedRuntimeFamilies = ["coreclr", "coreclr-compatible"];
        profile.AcceptedFrameworks =
        [
            new RuntimeFrameworkCompatibilityDefinition { Name = "Microsoft.NETCore.App", MinimumVersion = "9.0.0", MaximumVersion = "10.0.9" }
        ];
        var manifest = Manifest(metadata: null, derived: false) with { RuntimeRequirement = new ArtifactRuntimeRequirement("coreclr-compatible", [new FrameworkRequirement("Microsoft.NETCore.App", "10.0.0")], "anycpu", []) };

        RuntimeJobExecutor.ValidateCompatibility(manifest, profile);

        var wrongVersion = manifest with { RuntimeRequirement = manifest.RuntimeRequirement with { Frameworks = [new FrameworkRequirement("Microsoft.NETCore.App", "11.0.0")] } };
        var frameworkException = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(wrongVersion, profile));
        Assert.Equal("incompatible-framework", frameworkException.Code);

        var wrongFamily = manifest with { RuntimeRequirement = manifest.RuntimeRequirement with { Family = "netfx-clr-wine" } };
        var familyException = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(wrongFamily, profile));
        Assert.Equal("incompatible-artifact", familyException.Code);
    }

    [Fact]
    public void CoreClrRuntimeCanLoadOlderButNotNewerTargetFrameworkArtifacts()
    {
        var profile = Assert.Single(ValidOptions().Profiles);
        var manifest = Manifest(metadata: null, derived: false) with { ReferenceSetId = "net5-ref", TargetFramework = "net5.0", RuntimeRequirement = new ArtifactRuntimeRequirement("coreclr", [new FrameworkRequirement("Microsoft.NETCore.App", "5.0.0")], "anycpu", []) };

        RuntimeJobExecutor.ValidateCompatibility(manifest, profile);

        var newer = manifest with { ReferenceSetId = "net11-preview-ref", TargetFramework = "net11.0", RuntimeRequirement = manifest.RuntimeRequirement with { Frameworks = [new FrameworkRequirement("Microsoft.NETCore.App", "11.0.0")] } };
        var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateCompatibility(newer, profile));
        Assert.Equal("incompatible-framework", exception.Code);
    }

    [Fact]
    public async Task RuntimeContainerResourceMonitorRetainsTheLargestCgroupMemoryObservation()
    {
        using var handler = new RecordingDockerHandler
        {
            StatsPayload = """
                {"memory_stats":{"usage":4096,"max_usage":8192}}
                {"memory_stats":{"usage":16384,"max_usage":12288}}
                {"memory_stats":{"usage":8192,"max_usage":24576}}
                """
        };
        using var docker = CreateDockerClient(handler);

        await using var monitor = await docker.StartContainerResourceMonitorAsync(RecordingDockerHandler.ContainerId, TestContext.Current.CancellationToken);
        var usage = await monitor.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(3, usage.SampleCount);
        Assert.Equal(24576, usage.PeakMemoryBytes);
        Assert.Contains(handler.Requests, request => request.Method == HttpMethod.Get && request.Path == $"/v1.47/containers/{RecordingDockerHandler.ContainerId}/stats?stream=true&one-shot=false");
    }

    [Fact]
    public async Task RuntimeContainerResourceMonitorUsesOneShotSampleWhenStreamEndsBeforeFirstObservation()
    {
        using var handler = new RecordingDockerHandler { StatsPayload = string.Empty, StatsOneShotPayload = "{\"memory_stats\":{\"usage\":32768,\"max_usage\":65536}}" };
        using var docker = CreateDockerClient(handler);

        await using var monitor = await docker.StartContainerResourceMonitorAsync(RecordingDockerHandler.ContainerId, TestContext.Current.CancellationToken);
        var usage = await monitor.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, usage.SampleCount);
        Assert.Equal(65536, usage.PeakMemoryBytes);
        Assert.Contains(handler.Requests, request => request.Method == HttpMethod.Get && request.Path == $"/v1.47/containers/{RecordingDockerHandler.ContainerId}/stats?stream=false&one-shot=true");
    }

    [Fact]
    public async Task RuntimeContainerResourceMonitorReportsOversizedFirstSampleWithoutCancellation()
    {
        using var handler = new RecordingDockerHandler { StatsPayload = new string('x', (1024 * 1024) + 1) };
        using var docker = CreateDockerClient(handler);
        await using var monitor = await docker.StartContainerResourceMonitorAsync(RecordingDockerHandler.ContainerId, TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<DockerEngineException>(() => monitor.WaitForFirstSampleAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Contains("oversized container-stats sample", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimeContainerResourceMonitorRejectsNaturalEndBeforeCheckpointSample()
    {
        using var handler = new RecordingDockerHandler { StatsPayload = "{\"memory_stats\":{\"usage\":4096,\"max_usage\":8192}}" };
        using var docker = CreateDockerClient(handler);
        await using var monitor = await docker.StartContainerResourceMonitorAsync(RecordingDockerHandler.ContainerId, TestContext.Current.CancellationToken);
        await monitor.WaitForFirstSampleAsync(TestContext.Current.CancellationToken);
        var checkpoint = monitor.SampleCount;

        var exception = await Assert.ThrowsAsync<DockerEngineException>(() => monitor.WaitForSampleAfterAsync(checkpoint, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Contains("container-stats", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ended before", exception.Message, StringComparison.Ordinal);
        Assert.Contains("sample", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RuntimeImageInspectionClosesTheImmutableReferenceAgainstDockerIdentityAndSize()
    {
        var digest = new string('b', 64);
        var reference = $"registry.example/sharplabnext/runtime@sha256:{digest}";
        using var handler = new RecordingDockerHandler
        {
            ImageInspectionPayload = $$"""
                {
                  "Id":"sha256:{{new string('c', 64)}}",
                  "RepoDigests":["{{reference}}"],
                  "Size":123456789,
                  "Os":"linux",
                  "Architecture":"amd64"
                }
                """
        };
        using var docker = CreateDockerClient(handler);

        var inspection = await docker.InspectImageAsync(reference, TestContext.Current.CancellationToken);

        Assert.Equal(reference, inspection.ImmutableReference);
        Assert.Equal($"sha256:{new string('c', 64)}", inspection.ImageId);
        Assert.Equal(123456789, inspection.SizeBytes);
        Assert.Equal("linux", inspection.OperatingSystem);
        Assert.Equal("amd64", inspection.Architecture);
        Assert.Contains(reference, inspection.RepoDigests);
        await Assert.ThrowsAsync<ArgumentException>(() => docker.InspectImageAsync("sharplabnext/runtime:mutable", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{not-json}")]
    [InlineData("{\"memory_stats\":{\"usage\":0,\"max_usage\":0}}")]
    public async Task RuntimeContainerResourceMonitorRejectsMissingOrMalformedMemoryEvidence(string statsPayload)
    {
        using var handler = new RecordingDockerHandler { StatsPayload = statsPayload };
        using var docker = CreateDockerClient(handler);
        await using var monitor = await docker.StartContainerResourceMonitorAsync(RecordingDockerHandler.ContainerId, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<DockerEngineException>(() => monitor.StopAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RuntimeImageInspectionRejectsARepositoryDigestThatDockerDidNotRetain()
    {
        var reference = $"registry.example/sharplabnext/runtime@sha256:{new string('b', 64)}";
        using var handler = new RecordingDockerHandler
        {
            ImageInspectionPayload = $$"""
                {
                  "Id":"sha256:{{new string('c', 64)}}",
                  "RepoDigests":["registry.example/sharplabnext/other@sha256:{{new string('d', 64)}}"],
                  "Size":123456789,
                  "Os":"linux",
                  "Architecture":"amd64"
                }
                """
        };
        using var docker = CreateDockerClient(handler);

        await Assert.ThrowsAsync<DockerEngineException>(() => docker.InspectImageAsync(reference, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void RuntimeWorkspaceArchiveOwnsParentDirectoriesForSandboxCleanup()
    {
        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            var directories = new HashSet<string>(StringComparer.Ordinal);
            RuntimeJobExecutor.WriteArchiveEntry(writer, directories, ".sharplabnext/stdin.txt", new MemoryStream("first"u8.ToArray(), writable: false));
            RuntimeJobExecutor.WriteArchiveEntry(writer, directories, ".sharplabnext/ready", new MemoryStream("ready\n"u8.ToArray(), writable: false));
        }

        archive.Position = 0;
        using var reader = new TarReader(archive, leaveOpen: true);
        var entries = new List<TarEntry>();
        while (reader.GetNextEntry(copyData: false) is { } entry)
            entries.Add(entry);

        Assert.Collection(
            entries,
            directory =>
            {
                Assert.Equal(".sharplabnext", directory.Name);
                Assert.Equal(TarEntryType.Directory, directory.EntryType);
                Assert.Equal(1654, directory.Uid);
                Assert.Equal(1654, directory.Gid);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, directory.Mode);
            },
            stdin => Assert.Equal(".sharplabnext/stdin.txt", stdin.Name),
            ready => Assert.Equal(".sharplabnext/ready", ready.Name));
    }

    [Fact]
    public void WineRuntimeWorkspaceArchiveIsOwnedByRootWithoutCapabilities()
    {
        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            RuntimeJobExecutor.WriteArchiveEntry(writer, new HashSet<string>(StringComparer.Ordinal), ".sharplabnext/ready", new MemoryStream("ready\n"u8.ToArray(), writable: false), uid: 0, gid: 0);
        }

        archive.Position = 0;
        using var reader = new TarReader(archive, leaveOpen: true);
        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            Assert.Equal(0, entry.Uid);
            Assert.Equal(0, entry.Gid);
        }
    }

    [Theory]
    [InlineData(".sharplabnext", true)]
    [InlineData(".sharplabnext/ready", true)]
    [InlineData(".sharplabnext/stdin.txt", true)]
    [InlineData(".sharplabnext-user/file", false)]
    [InlineData("app.dll", false)]
    public void RuntimeWorkspaceRecognizesSupervisorReservedPaths(string path, bool expected)
    {
        Assert.Equal(expected, RuntimeJobExecutor.IsSupervisorWorkspacePath(path));
    }

    [Fact]
    public async Task WorkspaceMaterializerStartsTmpfsKeeperBeforeUploadingArchive()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        await using var archive = new MemoryStream("tar payload"u8.ToArray());

        var materialization = await docker.MaterializeWorkspaceAsync("operation-1", "release-1", "runtime-image:test", archive, new RuntimeSecurityPolicyOptions(), RuntimeContainerIsolationKind.Standard, "com.sharplabnext.runtime-job", "candidate-scope-1", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(RecordingDockerHandler.ContainerId, materialization.MaterializerContainerId);
        Assert.Null(materialization.MeasurementVolumeName);
        Assert.Collection(
            handler.Requests,
            request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("/v1.47/volumes/create", request.Path);
                using var body = JsonDocument.Parse(request.Body!);
                Assert.Equal("local", body.RootElement.GetProperty("Driver").GetString());
                var driverOptions = body.RootElement.GetProperty("DriverOpts");
                Assert.Equal("tmpfs", driverOptions.GetProperty("type").GetString());
                Assert.Equal("tmpfs", driverOptions.GetProperty("device").GetString());
                Assert.Contains("uid=1654,gid=1654", driverOptions.GetProperty("o").GetString(), StringComparison.Ordinal);
            },
            request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.StartsWith("/v1.47/containers/create?name=sln-materialize-", request.Path, StringComparison.Ordinal);
                using var body = JsonDocument.Parse(request.Body!);
                Assert.Equal("/bin/sh", body.RootElement.GetProperty("Entrypoint")[0].GetString());
                Assert.Equal("1654:1654", body.RootElement.GetProperty("User").GetString());
                Assert.Contains(
                    "trap 'rm -rf -- /workspace/* /workspace/.[!.]* /workspace/..?*; exit $?' TERM INT",
                    body.RootElement.GetProperty("Cmd")[1].GetString(),
                    StringComparison.Ordinal);
                Assert.Contains("while :; do sleep 2147483647 & wait $!; done", body.RootElement.GetProperty("Cmd")[1].GetString(), StringComparison.Ordinal);
                var hostConfig = body.RootElement.GetProperty("HostConfig");
                Assert.False(hostConfig.TryGetProperty("Init", out _));
                Assert.Equal("none", hostConfig.GetProperty("LogConfig").GetProperty("Type").GetString());
                var mount = Assert.Single(hostConfig.GetProperty("Mounts").EnumerateArray());
                Assert.Equal("/workspace", mount.GetProperty("Target").GetString());
                Assert.False(mount.GetProperty("ReadOnly").GetBoolean());
            },
            request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal($"/v1.47/containers/{RecordingDockerHandler.ContainerId}/start", request.Path);
            },
            request =>
            {
                Assert.Equal(HttpMethod.Put, request.Method);
                Assert.Equal($"/v1.47/containers/{RecordingDockerHandler.ContainerId}/archive?path=%2Fworkspace", request.Path);
                Assert.Equal("application/x-tar", request.ContentType);
                Assert.Equal("tar payload", request.Body);
            });
    }

    [Fact]
    public async Task PerformanceWorkspaceUsesASeparateBoundedMeasurementVolume()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        await using var archive = new MemoryStream("tar payload"u8.ToArray());

        var materialization = await docker.MaterializeWorkspaceAsync("operation-1", "release-1", "runtime-image:test", archive, new RuntimeSecurityPolicyOptions(), RuntimeContainerIsolationKind.Standard, "com.sharplabnext.runtime-job", "candidate-scope-1", createMeasurementControl: true, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(materialization.MeasurementVolumeName);
        Assert.NotEqual(materialization.VolumeName, materialization.MeasurementVolumeName);
        var volumeRequests = handler.Requests.Where(static request => request.Method == HttpMethod.Post && request.Path == "/v1.47/volumes/create").ToArray();
        Assert.Equal(2, volumeRequests.Length);
        using var workspaceVolume = JsonDocument.Parse(volumeRequests[0].Body!);
        using var measurementVolume = JsonDocument.Parse(volumeRequests[1].Body!);
        Assert.Equal(materialization.VolumeName, workspaceVolume.RootElement.GetProperty("Name").GetString());
        Assert.Equal(materialization.MeasurementVolumeName, measurementVolume.RootElement.GetProperty("Name").GetString());
        Assert.Equal("noexec,nosuid,nodev,size=65536,uid=1654,gid=1654,mode=0700", measurementVolume.RootElement.GetProperty("DriverOpts").GetProperty("o").GetString());
        var measurementLabels = measurementVolume.RootElement.GetProperty("Labels");
        Assert.Equal("workspace", measurementLabels.GetProperty("com.sharplabnext.runtime-job").GetString());
        Assert.Equal("true", measurementLabels.GetProperty("com.sharplabnext.measurement-control").GetString());

        var createRequest = Assert.Single(handler.Requests, static request => request.Method == HttpMethod.Post && request.Path.StartsWith("/v1.47/containers/create?name=sln-materialize-", StringComparison.Ordinal));
        using var materializer = JsonDocument.Parse(createRequest.Body!);
        var mounts = materializer.RootElement.GetProperty("HostConfig").GetProperty("Mounts").EnumerateArray().ToArray();
        var workspace = Assert.Single(mounts);
        Assert.Equal(materialization.VolumeName, workspace.GetProperty("Source").GetString());
        Assert.Equal("/workspace", workspace.GetProperty("Target").GetString());
        Assert.False(workspace.GetProperty("ReadOnly").GetBoolean());
        Assert.DoesNotContain(mounts, static mount => mount.GetProperty("Target").GetString() == "/measurement");
    }

    [Fact]
    public async Task WineWorkspaceMaterializerAndVolumeAreRootOwned()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        await using var archive = new MemoryStream("tar payload"u8.ToArray());

        await docker.MaterializeWorkspaceAsync("operation-1", "release-1", "runtime-image:test", archive, new RuntimeSecurityPolicyOptions(), RuntimeContainerIsolationKind.WineRoot, "com.sharplabnext.runtime-job", "candidate-scope-1", cancellationToken: TestContext.Current.CancellationToken);

        using var volume = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.Contains("uid=0,gid=0,mode=0700", volume.RootElement.GetProperty("DriverOpts").GetProperty("o").GetString(), StringComparison.Ordinal);
        using var materializer = JsonDocument.Parse(handler.Requests[1].Body!);
        Assert.Equal("0:0", materializer.RootElement.GetProperty("User").GetString());
        var host = materializer.RootElement.GetProperty("HostConfig");
        Assert.True(host.GetProperty("ReadonlyRootfs").GetBoolean());
        Assert.Equal("ALL", Assert.Single(host.GetProperty("CapDrop").EnumerateArray()).GetString());
        Assert.Contains(host.GetProperty("SecurityOpt").EnumerateArray(), static value => value.GetString() == "no-new-privileges:true");
    }

    [Fact]
    public async Task WineCoreClrWorkspaceMaterializerAndVolumeAreOwnedByExecutionUser()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        await using var archive = new MemoryStream("tar payload"u8.ToArray());

        await docker.MaterializeWorkspaceAsync("operation-1", "release-1", "runtime-image:test", archive, new RuntimeSecurityPolicyOptions(), RuntimeContainerIsolationKind.WineNonRoot, "com.sharplabnext.runtime-job", "candidate-scope-1", cancellationToken: TestContext.Current.CancellationToken);

        using var volume = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.Contains("uid=1654,gid=1654,mode=0700", volume.RootElement.GetProperty("DriverOpts").GetProperty("o").GetString(), StringComparison.Ordinal);
        using var materializer = JsonDocument.Parse(handler.Requests[1].Body!);
        Assert.Equal("1654:1654", materializer.RootElement.GetProperty("User").GetString());
    }

    [Fact]
    public async Task WorkspaceMaterializerStopUsesBoundedGracefulDockerApi()
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);

        await docker.StopContainerAsync(RecordingDockerHandler.ContainerId, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"/v1.47/containers/{RecordingDockerHandler.ContainerId}/stop?t=2", request.Path);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => docker.StopContainerAsync(RecordingDockerHandler.ContainerId, TimeSpan.FromSeconds(11), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.NotModified)]
    public async Task WorkspaceMaterializerStopFailsClosedWhenKeeperIsMissingOrAlreadyStopped(HttpStatusCode statusCode)
    {
        using var handler = new RecordingDockerHandler { StopStatusCode = statusCode };
        using var docker = CreateDockerClient(handler);

        await Assert.ThrowsAsync<DockerEngineException>(() => docker.StopContainerAsync(RecordingDockerHandler.ContainerId, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ArchiveUploadFailureLeavesCallerOwnedStreamOpenForRetry()
    {
        using var handler = new RecordingDockerHandler { ArchiveStatusCode = HttpStatusCode.BadGateway };
        using var docker = CreateDockerClient(handler);
        await using var archive = new MemoryStream("retryable tar payload"u8.ToArray());

        await Assert.ThrowsAsync<DockerEngineException>(() => docker.UploadArchiveAsync(RecordingDockerHandler.ContainerId, archive, cancellationToken: TestContext.Current.CancellationToken));

        Assert.True(archive.CanRead);
        Assert.True(archive.CanSeek);
        archive.Position = 0;
        handler.ArchiveStatusCode = HttpStatusCode.OK;
        await docker.UploadArchiveAsync(RecordingDockerHandler.ContainerId, archive, destinationPath: "/measurement", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["retryable tar payload", "retryable tar payload"], handler.Requests.Select(static request => request.Body));
        Assert.Equal(
            [
                $"/v1.47/containers/{RecordingDockerHandler.ContainerId}/archive?path=%2Fworkspace",
                $"/v1.47/containers/{RecordingDockerHandler.ContainerId}/archive?path=%2Fmeasurement&copyUIDGID=true"
            ],
            handler.Requests.Select(static request => request.Path));
    }

    [Theory]
    [InlineData("/tmp")]
    [InlineData("/etc")]
    public async Task ArchiveUploadRejectsDestinationsOutsideReviewedWritableMounts(string destinationPath)
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);
        await using var archive = new MemoryStream("signal"u8.ToArray());

        await Assert.ThrowsAsync<ArgumentException>(() => docker.UploadArchiveAsync(RecordingDockerHandler.ContainerId, archive, destinationPath, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("cgroup-v1")]
    [InlineData("cgroup-v2")]
    public async Task RuntimeMeasurementPollsAndAcceptsOneCanonicalSidecarCompletion(string cgroupKind)
    {
        using var handler = new RecordingDockerHandler();
        handler.ArchiveReadResponses.Enqueue(new HttpResponseMessage(HttpStatusCode.NotFound));
        handler.ArchiveReadResponses.Enqueue(CreateArchiveResponse(CreateRuntimeMeasurementArchive($"completion-{RuntimeMeasurementToken}", CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", cgroupKind, peakMemoryBytes: "8192"))));
        using var docker = CreateDockerClient(handler);

        var measurement = await docker.WaitForRuntimeMeasurementAsync(RuntimeMeasurementSidecarId, RuntimeMeasurementToken, RuntimeTargetContainerId, TestContext.Current.CancellationToken);

        Assert.Equal(cgroupKind, measurement.CgroupKind);
        Assert.Equal(8192, measurement.PeakMemoryBytes);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(
            handler.Requests,
            request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal($"/v1.47/containers/{RuntimeMeasurementSidecarId}/archive?" + $"path=%2Fmeasurement%2Fcompletion-{RuntimeMeasurementToken}", request.Path);
            });
    }

    [Fact]
    public async Task RuntimeMeasurementAcceptsCanonicalArmedRecordBoundToTarget()
    {
        using var handler = new RecordingDockerHandler();
        handler.ArchiveReadResponses.Enqueue(CreateArchiveResponse(CreateRuntimeMeasurementArchive($"armed-{RuntimeMeasurementToken}", CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-armed-v1", "cgroup-v2"))));
        using var docker = CreateDockerClient(handler);

        await docker.WaitForRuntimeMeasurementArmedAsync(RuntimeMeasurementSidecarId, RuntimeMeasurementToken, RuntimeTargetContainerId, TestContext.Current.CancellationToken);

        var request = Assert.Single(handler.Requests);
        Assert.Equal($"/v1.47/containers/{RuntimeMeasurementSidecarId}/archive?" + $"path=%2Fmeasurement%2Farmed-{RuntimeMeasurementToken}", request.Path);
    }

    [Theory]
    [InlineData("wrong-token")]
    [InlineData("wrong-target")]
    [InlineData("wrong-header")]
    [InlineData("wrong-cgroup")]
    public async Task RuntimeMeasurementRejectsMalformedArmedRecord(string scenario)
    {
        using var handler = new RecordingDockerHandler();
        handler.ArchiveReadResponses.Enqueue(CreateArchiveResponse(CreateRuntimeMeasurementArchive($"armed-{RuntimeMeasurementToken}", CreateInvalidRuntimeMeasurementArmedPayload(scenario))));
        using var docker = CreateDockerClient(handler);

        await Assert.ThrowsAsync<DockerEngineException>(() => docker.WaitForRuntimeMeasurementArmedAsync(RuntimeMeasurementSidecarId, RuntimeMeasurementToken, RuntimeTargetContainerId, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("duplicate", "unexpected additional entry")]
    [InlineData("symbolic-link", "one canonical regular measurement file")]
    [InlineData("hard-link", "one canonical regular measurement file")]
    [InlineData("additional", "unexpected additional entry")]
    [InlineData("wrong-name", "one canonical regular measurement file")]
    [InlineData("wrong-uid", "one canonical regular measurement file")]
    [InlineData("wrong-gid", "one canonical regular measurement file")]
    [InlineData("wrong-mode", "one canonical regular measurement file")]
    [InlineData("empty", "one canonical regular measurement file")]
    [InlineData("oversized", "one canonical regular measurement file")]
    public async Task RuntimeMeasurementRejectsNoncanonicalArchiveShape(string scenario, string expectedMessage)
    {
        using var handler = new RecordingDockerHandler();
        handler.ArchiveReadResponses.Enqueue(CreateArchiveResponse(CreateRuntimeMeasurementArchive($"completion-{RuntimeMeasurementToken}", CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", "cgroup-v2", peakMemoryBytes: "8192"), scenario)));
        using var docker = CreateDockerClient(handler);

        var exception = await Assert.ThrowsAsync<DockerEngineException>(() => docker.WaitForRuntimeMeasurementAsync(RuntimeMeasurementSidecarId, RuntimeMeasurementToken, RuntimeTargetContainerId, TestContext.Current.CancellationToken));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("wrong-token", "malformed or noncanonical")]
    [InlineData("wrong-target", "malformed or noncanonical")]
    [InlineData("wrong-header", "malformed or noncanonical")]
    [InlineData("wrong-cgroup", "malformed or noncanonical")]
    [InlineData("zero-peak", "malformed or noncanonical")]
    [InlineData("leading-zero-peak", "malformed or noncanonical")]
    [InlineData("overflow-peak", "malformed or noncanonical")]
    [InlineData("crlf", "not canonical ASCII")]
    [InlineData("missing-final-lf", "malformed or noncanonical")]
    [InlineData("extra-line", "malformed or noncanonical")]
    [InlineData("non-ascii", "not canonical ASCII")]
    public async Task RuntimeMeasurementRejectsMalformedOrNoncanonicalPayload(string scenario, string expectedMessage)
    {
        using var handler = new RecordingDockerHandler();
        handler.ArchiveReadResponses.Enqueue(CreateArchiveResponse(CreateRuntimeMeasurementArchive($"completion-{RuntimeMeasurementToken}", CreateInvalidRuntimeMeasurementPayload(scenario))));
        using var docker = CreateDockerClient(handler);

        var exception = await Assert.ThrowsAsync<DockerEngineException>(() => docker.WaitForRuntimeMeasurementAsync(RuntimeMeasurementSidecarId, RuntimeMeasurementToken, RuntimeTargetContainerId, TestContext.Current.CancellationToken));

        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("0123456789abcdef")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdeg")]
    public async Task RuntimeMeasurementRejectsInvalidTokenBeforeDockerRequest(string token)
    {
        using var handler = new RecordingDockerHandler();
        using var docker = CreateDockerClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => docker.WaitForRuntimeMeasurementAsync(RuntimeMeasurementSidecarId, token, RuntimeTargetContainerId, TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RuntimeSessionReusesStoppedContainerAndCyclesTmpfsKeeperAfterEveryJob()
    {
        var root = FindRepositoryRoot();
        var options = ValidOptions();
        var fakeDocker = new SessionDockerClient();
        var sandbox = RuntimeSandboxPolicy.Load(
            new RuntimeSandboxOptions { SeccompProfilePath = Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "security", "runtime-job-seccomp.v1.json") },
            root);
        var sessions = new RuntimeSessionRegistry(fakeDocker, Options.Create(options), sandbox, NullLogger<RuntimeSessionRegistry>.Instance);
        var request = new RuntimeSessionRequest(
            "rs_0123456789abcdef",
            "release-1",
            "runtime-image:test",
            ["dotnet", "/opt/sharplabnext/SharpLabNext.Runner.dll", "app.dll"],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["MODE"] = "run" },
            options.SecurityPolicies[0],
            RuntimeContainerIsolationKind.Standard,
            WinePrefixPath: null,
            options.ContainerLabel,
            options.ResourceScope);

        await using var firstArchive = new MemoryStream("first"u8.ToArray());
        var first = await sessions.AcquireAsync(request, firstArchive, TestContext.Current.CancellationToken);
        Assert.False(first.Reused);
        Assert.Equal("runtime-1", first.ContainerId);
        await first.CompleteAsync(reusable: true);

        await using var secondArchive = new MemoryStream("second"u8.ToArray());
        var second = await sessions.AcquireAsync(request, secondArchive, TestContext.Current.CancellationToken);
        Assert.True(second.Reused);
        Assert.Equal(first.ContainerId, second.ContainerId);
        await second.CompleteAsync(reusable: true);
        await sessions.ReleaseAsync(request.SessionId, TestContext.Current.CancellationToken);

        Assert.Equal(1, fakeDocker.RuntimeContainerCreates);
        Assert.Equal(["first", "second"], fakeDocker.UploadedArchives);
        Assert.Equal(["materializer-1", "materializer-1"], fakeDocker.StartedContainers);
        Assert.Equal(["materializer-1", "materializer-1"], fakeDocker.StoppedContainers);
        Assert.Equal(
            [
                "start:materializer-1",
                "upload:first",
                "stop:materializer-1",
                "start:materializer-1",
                "upload:second",
                "stop:materializer-1"
            ],
            fakeDocker.WorkspaceLifecycle);
        Assert.Contains("runtime-1", fakeDocker.RemovedContainers);
        Assert.Contains("materializer-1", fakeDocker.RemovedContainers);
        Assert.Contains("workspace-1", fakeDocker.RemovedVolumes);
    }

    [Fact]
    public async Task RuntimeSessionNeverReleasedIsRemovedOnceIdlePastItsMaximumAge()
    {
        var root = FindRepositoryRoot();
        var options = ValidOptions();
        var fakeDocker = new SessionDockerClient();
        var sandbox = RuntimeSandboxPolicy.Load(
            new RuntimeSandboxOptions { SeccompProfilePath = Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "security", "runtime-job-seccomp.v1.json") },
            root);
        var sessions = new RuntimeSessionRegistry(fakeDocker, Options.Create(options), sandbox, NullLogger<RuntimeSessionRegistry>.Instance);
        var request = new RuntimeSessionRequest("rs_0123456789abcdef", "release-1", "runtime-image:test", ["dotnet", "/opt/sharplabnext/SharpLabNext.Runner.dll", "app.dll"], new Dictionary<string, string>(StringComparer.Ordinal), options.SecurityPolicies[0], RuntimeContainerIsolationKind.Standard, WinePrefixPath: null, options.ContainerLabel, options.ResourceScope);
        await using var archive = new MemoryStream("first"u8.ToArray());
        var lease = await sessions.AcquireAsync(request, archive, TestContext.Current.CancellationToken);
        await lease.CompleteAsync(reusable: true);

        Assert.Equal(0, await sessions.RemoveIdleSessionsAsync(DateTimeOffset.UtcNow));
        Assert.Equal(1, await sessions.RemoveIdleSessionsAsync(DateTimeOffset.UtcNow.AddSeconds(options.SessionMaximumAgeSeconds + 1)));

        Assert.Contains("runtime-1", fakeDocker.RemovedContainers);
        Assert.Contains("workspace-1", fakeDocker.RemovedVolumes);
    }

    [Fact]
    public async Task RuntimeSessionReleasedBeforeAcquireRejectsWithoutCreatingDockerResources()
    {
        var root = FindRepositoryRoot();
        var options = ValidOptions();
        var fakeDocker = new SessionDockerClient();
        var sandbox = RuntimeSandboxPolicy.Load(
            new RuntimeSandboxOptions { SeccompProfilePath = Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "security", "runtime-job-seccomp.v1.json") },
            root);
        var sessions = new RuntimeSessionRegistry(fakeDocker, Options.Create(options), sandbox, NullLogger<RuntimeSessionRegistry>.Instance);
        var request = new RuntimeSessionRequest(
            "rs_released_before_acquire",
            "release-1",
            "runtime-image:test",
            ["dotnet", "/opt/sharplabnext/SharpLabNext.Runner.dll", "app.dll"],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["MODE"] = "run" },
            options.SecurityPolicies[0],
            RuntimeContainerIsolationKind.Standard,
            WinePrefixPath: null,
            options.ContainerLabel,
            options.ResourceScope);

        await sessions.ReleaseAsync(request.SessionId, TestContext.Current.CancellationToken);
        await using var archive = new MemoryStream("must-not-upload"u8.ToArray());

        await Assert.ThrowsAsync<RuntimeSessionClosingException>(() => sessions.AcquireAsync(request, archive, TestContext.Current.CancellationToken));
        Assert.Equal(0, fakeDocker.RuntimeContainerCreates);
        Assert.Empty(fakeDocker.UploadedArchives);
        Assert.Empty(fakeDocker.StartedContainers);
        Assert.Empty(fakeDocker.RemovedContainers);
        Assert.Empty(fakeDocker.RemovedVolumes);
    }

    [Fact]
    public async Task RuntimeSessionReleasedBeforeOneShotAdmissionRejectsWhenReuseIsDisabled()
    {
        var fakeDocker = new SessionDockerClient();
        var (sessions, request) = CreateRuntimeSessionFixture(fakeDocker, "rs_released_before_one_shot", sessionReuseEnabled: false);
        Assert.False(sessions.Enabled);

        await sessions.ReleaseAsync(request.SessionId, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<RuntimeSessionClosingException>(() => sessions.AcquireOneShotAdmissionAsync(request.SessionId, TestContext.Current.CancellationToken));
        Assert.Equal(0, fakeDocker.RuntimeContainerCreates);
        Assert.Empty(fakeDocker.UploadedArchives);
        Assert.Empty(fakeDocker.StartedContainers);
        Assert.Empty(fakeDocker.RemovedContainers);
        Assert.Empty(fakeDocker.RemovedVolumes);
    }

    [Fact]
    public async Task ReleasedRuntimeSessionCannotCreateOneShotDockerResourcesWhenReuseIsDisabled()
    {
        const string sessionId = "rs_released_executor_one_shot";
        var options = ValidOptions();
        options.SessionReuseEnabled = false;
        var fakeDocker = new SessionDockerClient();
        var root = FindRepositoryRoot();
        var sandbox = RuntimeSandboxPolicy.Load(
            new RuntimeSandboxOptions { SeccompProfilePath = Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "security", "runtime-job-seccomp.v1.json") },
            root);
        var sessions = new RuntimeSessionRegistry(fakeDocker, Options.Create(options), sandbox, NullLogger<RuntimeSessionRegistry>.Instance);
        var artifactStore = new RuntimeArtifactStoreClient(new ArtifactBundleDescriptor(Manifest(metadata: null, derived: false), []));
        var operations = new OperationStore();
        await using var scheduler = new BoundedOperationScheduler(
            operations,
            new OperationExecutionOptions { QueueCapacity = 1, WorkerConcurrency = 1, ExecutorId = "runtime-session-test" });
        var executor = new RuntimeJobExecutor(operations, scheduler, artifactStore, fakeDocker, sessions, Options.Create(options), new ServiceIdentity("runtime-supervisor", ServiceKind.RuntimeSupervisor, "release-1", ProtocolVersion.WorkerV1, [], "ready"), NullLogger<RuntimeJobExecutor>.Instance);
        var request = new RunRequest("released-one-shot-run", "released-one-shot-run-key", "pr_released_one_shot", artifactStore.Descriptor.Manifest.ArtifactId, "dotnet-10-linux-x64", new RunOptions([], null, RunInstrumentation.None, "runtime-job-default"), DateTimeOffset.UtcNow.AddMinutes(1));
        var operation = operations.Start(request.RequestId, request.IdempotencyKey, OperationKind.Run, "runtime-session-test-trace", DateTimeOffset.UtcNow);

        await sessions.ReleaseAsync(sessionId, TestContext.Current.CancellationToken);
        executor.QueueRun(operation, request, sessionId);
        var state = await WaitForTerminalAsync(operations, operation.Handle.OperationId);

        Assert.Equal(OperationStatus.Failed, state.Status);
        Assert.Equal("runtime-job-failed", state.Error?.Code);
        Assert.Equal(0, fakeDocker.RuntimeContainerCreates);
        Assert.Empty(fakeDocker.UploadedArchives);
        Assert.Empty(fakeDocker.StartedContainers);
        Assert.Empty(fakeDocker.RemovedContainers);
        Assert.Empty(fakeDocker.RemovedVolumes);
    }

    [Fact]
    public async Task OneShotMaterializerRemovalFailureIsRetriedBeforeWorkspaceVolumeCleanup()
    {
        var options = ValidOptions();
        var fakeDocker = new SessionDockerClient { NextRemoveContainerException = new HttpRequestException("Transient materializer removal failure.") };
        var root = FindRepositoryRoot();
        var sandbox = RuntimeSandboxPolicy.Load(
            new RuntimeSandboxOptions { SeccompProfilePath = Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "security", "runtime-job-seccomp.v1.json") },
            root);
        var sessions = new RuntimeSessionRegistry(fakeDocker, Options.Create(options), sandbox, NullLogger<RuntimeSessionRegistry>.Instance);
        var artifactStore = new RuntimeArtifactStoreClient(new ArtifactBundleDescriptor(Manifest(metadata: null, derived: false), []));
        var operations = new OperationStore();
        await using var scheduler = new BoundedOperationScheduler(
            operations,
            new OperationExecutionOptions { QueueCapacity = 1, WorkerConcurrency = 1, ExecutorId = "runtime-one-shot-cleanup-test" });
        var executor = new RuntimeJobExecutor(operations, scheduler, artifactStore, fakeDocker, sessions, Options.Create(options), new ServiceIdentity("runtime-supervisor", ServiceKind.RuntimeSupervisor, "release-1", ProtocolVersion.WorkerV1, [], "ready"), NullLogger<RuntimeJobExecutor>.Instance);
        var request = new RunRequest("one-shot-cleanup-retry", "one-shot-cleanup-retry-key", "pr_one_shot_cleanup_retry", artifactStore.Descriptor.Manifest.ArtifactId, "dotnet-10-linux-x64", new RunOptions([], null, RunInstrumentation.None, "runtime-job-default"), DateTimeOffset.UtcNow.AddMinutes(1));
        var operation = operations.Start(request.RequestId, request.IdempotencyKey, OperationKind.Run, "runtime-one-shot-cleanup-trace", DateTimeOffset.UtcNow);

        executor.QueueRun(operation, request);
        await WaitForTerminalAsync(operations, operation.Handle.OperationId);
        for (var attempt = 0; attempt < 200 && fakeDocker.RemovedVolumes.Count == 0; attempt++)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        Assert.Equal(["materializer-1", "runtime-1", "materializer-1"], fakeDocker.RemoveContainerAttempts);
        Assert.Equal(
            [
                "remove-failed:materializer-1",
                "remove:runtime-1",
                "remove:materializer-1",
                "volume:workspace-1"
            ],
            fakeDocker.CleanupLifecycle);
        Assert.Equal(["workspace-1"], fakeDocker.RemovedVolumes);
    }

    [Fact]
    public async Task RuntimeSessionIsolationChangeDestroysThePreviousContainer()
    {
        var fakeDocker = new SessionDockerClient();
        var (sessions, request) = CreateRuntimeSessionFixture(fakeDocker, "rs_isolation_change");
        await using var firstArchive = new MemoryStream("standard"u8.ToArray());
        var first = await sessions.AcquireAsync(request, firstArchive, TestContext.Current.CancellationToken);
        await first.CompleteAsync(reusable: true);

        await using var secondArchive = new MemoryStream("wine"u8.ToArray());
        var second = await sessions.AcquireAsync(
            request with { IsolationKind = RuntimeContainerIsolationKind.WineRoot, WinePrefixPath = "/opt/wine-dotnet" },
            secondArchive,
            TestContext.Current.CancellationToken);

        Assert.False(second.Reused);
        Assert.Equal("runtime-2", second.ContainerId);
        Assert.Equal([RuntimeContainerIsolationKind.Standard, RuntimeContainerIsolationKind.WineRoot], fakeDocker.CreatedSpecs.Select(static spec => spec.IsolationKind));
        Assert.Contains("runtime-1", fakeDocker.RemovedContainers);
        await second.CompleteAsync(reusable: false);
    }

    [Theory]
    [InlineData("start")]
    [InlineData("upload")]
    public async Task RuntimeSessionKeeperStartOrUploadHttpFailureRemovesOldGenerationAndRebuildsOnce(string failurePoint)
    {
        var fakeDocker = new SessionDockerClient();
        var (sessions, request) = CreateRuntimeSessionFixture(fakeDocker, "rs_upload_http_failure");
        await using var firstArchive = new MemoryStream("first"u8.ToArray());
        var first = await sessions.AcquireAsync(request, firstArchive, TestContext.Current.CancellationToken);
        await first.CompleteAsync(reusable: true);
        if (failurePoint == "start")
            fakeDocker.NextStartContainerException = new HttpRequestException("Keeper start failed.");
        else
            fakeDocker.NextUploadArchiveException = new HttpRequestException("Docker archive upload failed.");

        await using var replacementArchive = new MemoryStream("replacement"u8.ToArray());
        var replacement = await sessions.AcquireAsync(request, replacementArchive, TestContext.Current.CancellationToken);

        Assert.False(replacement.Reused);
        Assert.Equal("runtime-2", replacement.ContainerId);
        Assert.Equal(2, fakeDocker.RuntimeContainerCreates);
        Assert.Equal(["first", "replacement"], fakeDocker.UploadedArchives);
        Assert.Contains("runtime-1", fakeDocker.RemovedContainers);
        Assert.Contains("materializer-1", fakeDocker.RemovedContainers);
        Assert.Contains("workspace-1", fakeDocker.RemovedVolumes);
        await replacement.CompleteAsync(reusable: false);
    }

    [Fact]
    public async Task RuntimeSessionUploadCancellationRemovesOldGenerationWithoutCreatingReplacement()
    {
        var fakeDocker = new SessionDockerClient();
        var (sessions, request) = CreateRuntimeSessionFixture(fakeDocker, "rs_upload_cancelled");
        await using var firstArchive = new MemoryStream("first"u8.ToArray());
        var first = await sessions.AcquireAsync(request, firstArchive, TestContext.Current.CancellationToken);
        await first.CompleteAsync(reusable: true);
        using var uploadCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        fakeDocker.BeforeNextUploadArchive = uploadCancellation.Cancel;
        fakeDocker.NextUploadArchiveException = new OperationCanceledException("Docker archive upload was cancelled.", innerException: null, uploadCancellation.Token);

        await using var cancelledArchive = new MemoryStream("cancelled"u8.ToArray());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sessions.AcquireAsync(request, cancelledArchive, uploadCancellation.Token));

        Assert.Equal(1, fakeDocker.RuntimeContainerCreates);
        Assert.Equal(["first"], fakeDocker.UploadedArchives);
        Assert.Contains("runtime-1", fakeDocker.RemovedContainers);
        Assert.Contains("materializer-1", fakeDocker.RemovedContainers);
        Assert.Contains("workspace-1", fakeDocker.RemovedVolumes);

        await using var recoveryArchive = new MemoryStream("recovery"u8.ToArray());
        var recovery = await sessions.AcquireAsync(request, recoveryArchive, TestContext.Current.CancellationToken);
        Assert.False(recovery.Reused);
        Assert.Equal("runtime-2", recovery.ContainerId);
        Assert.Equal(2, fakeDocker.RuntimeContainerCreates);
        await recovery.CompleteAsync(reusable: false);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("wait")]
    [InlineData("exit")]
    [InlineData("oom")]
    [InlineData("error")]
    public async Task RuntimeSessionWorkspaceCleanupFailureDoesNotEscapeAndForcesNewGeneration(string failurePoint)
    {
        var fakeDocker = new SessionDockerClient();
        var (sessions, request) = CreateRuntimeSessionFixture(fakeDocker, $"rs_cleanup_http_failure_{failurePoint}");
        await using var firstArchive = new MemoryStream("first"u8.ToArray());
        var first = await sessions.AcquireAsync(request, firstArchive, TestContext.Current.CancellationToken);
        switch (failurePoint)
        {
            case "stop":
                fakeDocker.NextStopContainerException = new HttpRequestException("Keeper stop failed.");
                break;
            case "wait":
                fakeDocker.NextWaitContainerException = new HttpRequestException("Cleanup wait failed.");
                break;
            case "exit":
                fakeDocker.NextWaitContainerExit = new RuntimeContainerExit(1, false, null);
                break;
            case "oom":
                fakeDocker.NextWaitContainerExit = new RuntimeContainerExit(137, true, null);
                break;
            case "error":
                fakeDocker.NextWaitContainerExit = new RuntimeContainerExit(0, false, "cleanup failed");
                break;
        }

        var completionException = await Record.ExceptionAsync(async () => await first.CompleteAsync(reusable: true));

        Assert.Null(completionException);
        Assert.Contains("runtime-1", fakeDocker.RemovedContainers);
        Assert.Contains("materializer-1", fakeDocker.RemovedContainers);
        Assert.Contains("workspace-1", fakeDocker.RemovedVolumes);

        await using var secondArchive = new MemoryStream("second"u8.ToArray());
        var second = await sessions.AcquireAsync(request, secondArchive, TestContext.Current.CancellationToken);
        Assert.False(second.Reused);
        Assert.Equal("runtime-2", second.ContainerId);
        Assert.Equal(2, fakeDocker.RuntimeContainerCreates);
        await second.CompleteAsync(reusable: false);
    }

    [Fact]
    public void VersionedSandboxProfileIsDigestVerifiedAndDenyByDefault()
    {
        var root = FindRepositoryRoot();
        var options = new RuntimeSandboxOptions { SeccompProfilePath = Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "security", "runtime-job-seccomp.v1.json") };

        var policy = RuntimeSandboxPolicy.Load(options, root);

        Assert.Equal(options.SeccompProfileSha256, policy.SeccompProfileSha256);
        Assert.Contains("no-new-privileges:true", policy.SecurityOptions);
        Assert.Contains(policy.SecurityOptions, static value => value.StartsWith("seccomp={", StringComparison.Ordinal));
        Assert.DoesNotContain(policy.SecurityOptions, static value => value.Contains("unconfined", StringComparison.Ordinal));
        Assert.Contains(policy.CreateUlimits(), static value => Equals(value["Name"], "core") && Equals(value["Hard"], 0L));
    }

    [Fact]
    public void SandboxProfileRejectsDigestMismatch()
    {
        var root = FindRepositoryRoot();
        var options = new RuntimeSandboxOptions { SeccompProfilePath = Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "security", "runtime-job-seccomp.v1.json"), SeccompProfileSha256 = $"sha256:{new string('0', 64)}" };

        var exception = Assert.Throws<InvalidOperationException>(() => RuntimeSandboxPolicy.Load(options, root));

        Assert.Contains("does not match", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RunRequestAcceptsExecutionFlowAsAProtocolMode()
    {
        var request = new RunRequest("request-1", "run:req_00000000-0000-4000-8000-000000000001", "resolution-1", new ArtifactRef($"sha256:{new string('a', 64)}"), "dotnet-10-linux-x64", new RunOptions([], null, RunInstrumentation.ExecutionFlow, "runtime-job-default"), DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.Null(RuntimeJobRequestValidator.Validate(request));
    }

    [Fact]
    public void RuntimeRequestRejectsControlCharactersInIdempotencyKey()
    {
        var request = new RunRequest("request-1", "run:req-1\nforged-log-line", "resolution-1", new ArtifactRef($"sha256:{new string('a', 64)}"), "dotnet-10-linux-x64", new RunOptions([], null, RunInstrumentation.None, "runtime-job-default"), DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.NotNull(RuntimeJobRequestValidator.Validate(request));
    }

    [Fact]
    public void ExecutionFlowRequiresRuntimeInstrumentationDerivation()
    {
        var manifest = Manifest(metadata: null, derived: false);

        var exception = Assert.Throws<RuntimeJobFailureException>(() => RuntimeJobExecutor.ValidateInstrumentation(manifest, RunInstrumentation.ExecutionFlow));

        Assert.Equal("execution-flow-artifact-required", exception.Code);
    }

    [Fact]
    public void ExecutionFlowAcceptsThePinnedInstrumentationProfile()
    {
        var manifest = Manifest(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["sharplabnext.instrumentation.transform"] = "runtime-instrumentation-v1",
                ["sharplabnext.instrumentation.profile"] = "execution-flow-v1"
            },
            derived: true);

        RuntimeJobExecutor.ValidateInstrumentation(manifest, RunInstrumentation.ExecutionFlow);
    }

    [Fact]
    public void JitRequestOnlyAllowsTheConfiguredProviderAndPolicies()
    {
        var request = new JitRequest("request-1", "idempotency-1", "resolution-1", new ArtifactRef($"sha256:{new string('a', 64)}"), "dotnet-10-linux-x64", new JitOptions(null, "tier0-diffable", "disabled", "arbitrary-command", "runtime-job-default"), DateTimeOffset.UtcNow.AddMinutes(1));

        Assert.NotNull(RuntimeJobRequestValidator.Validate(request));
    }

    [Theory]
    [InlineData(null, "*")]
    [InlineData("", "*")]
    [InlineData("Main", "*Main*")]
    [InlineData("Program.*", "Program:*")]
    [InlineData("SharpLabNext.RuntimeCapabilityProbe.Program.MultipleSequencePoints", "*SharpLabNext.RuntimeCapabilityProbe.Program:MultipleSequencePoints*")]
    [InlineData("Program:Main", "*Program:Main*")]
    [InlineData("Program..ctor", "*Program:.ctor*")]
    [InlineData("Program..cctor", "*Program:.cctor*")]
    public void JitEnvironmentUsesCoreClrMethodFilterGrammar(string? methodFilter, string expectedDisasmFilter)
    {
        var request = new JitRequest("request-1", "idempotency-1", "resolution-1", new ArtifactRef($"sha256:{new string('a', 64)}"), "dotnet-10-linux-x64", new JitOptions(methodFilter, "tier0-diffable", "disabled", "coreclr-jitdisasm", "runtime-job-default"), DateTimeOffset.UtcNow.AddMinutes(1));

        var environment = RuntimeJobExecutor.CreateJitEnvironment(Assert.Single(ValidOptions().Profiles), request, "SharpLabNext.User.dll");

        Assert.Equal(expectedDisasmFilter, environment["COMPlus_JitDisasm"]);
        Assert.Equal("SharpLabNext.User", environment["COMPlus_JitDisasmAssemblies"]);
        Assert.Equal("1", environment["COMPlus_JitDisasmWithCodeBytes"]);
        Assert.Equal("1", environment["DOTNET_JitDisasmWithCodeBytes"]);
        Assert.Equal("1", environment["COMPlus_RichDebugInfo"]);
        Assert.Equal("1", environment["DOTNET_RichDebugInfo"]);
        Assert.DoesNotContain("COMPlus_JitDisasmWithDebugInfo", environment);
        Assert.DoesNotContain("DOTNET_JitDisasmWithDebugInfo", environment);
        Assert.Equal("1", environment["DOTNET_EnableDiagnostics"]);
        Assert.Equal("0", environment["DOTNET_EnableDiagnostics_IPC"]);
        Assert.Equal("0", environment["DOTNET_EnableDiagnostics_Debugger"]);
        Assert.Equal("1", environment["DOTNET_EnableDiagnostics_Profiler"]);
        Assert.Equal("1", environment["CORECLR_ENABLE_PROFILING"]);
        Assert.Equal("/opt/sharplabnext/SharpLabNext.JitProfiler.so", environment["CORECLR_PROFILER_PATH"]);
        Assert.Equal("1", environment["SHARPLABNEXT_JIT_RESET_OUTPUT"]);
        Assert.Equal("SharpLabNext.User.dll", environment["SHARPLABNEXT_JIT_MAP_MODULE"]);
        Assert.Equal("/tmp/sharplabnext-jit.map", environment["SHARPLABNEXT_JIT_MAP_PATH"]);
        Assert.Equal("/tmp/sharplabnext-jit-rich.map", environment["SHARPLABNEXT_JIT_RICH_MAP_PATH"]);
    }

    [Fact]
    public void WineJitEnvironmentUsesWindowsPathsWithoutTheLinuxProfiler()
    {
        var profile = Assert.Single(ValidOptions().Profiles);
        profile.Container = new RuntimeContainerDefinition { IsolationKind = RuntimeContainerIsolationKinds.Wine, EnvironmentKind = RuntimeContainerEnvironmentKinds.Wine, ExecutionUser = RuntimeContainerExecutionUsers.NonRoot, WinePrefixPath = "/opt/wine-coreclr" };
        profile.Operations = new RuntimeProfileOperations
        {
            Jit = new RuntimeJitOperationDefinition
            {
                ImplementationId = RuntimeOperationImplementationIds.LegacyJitInspector,
                PathStyle = RuntimeOperationPathStyles.WineZ,
                SourceMappingKind = RuntimeJitSourceMappingKinds.None,
                Command = new RuntimeOperationCommandDefinition
                {
                    Executable = "/usr/lib/wine/wine64",
                    Argv =
                    [
                        @"C:\dotnet\dotnet.exe",
                        @"Z:\opt\sharplabnext\SharpLabNext.LegacyJitInspector.dll",
                        "jit",
                        RuntimeOperationPlaceholders.EntryAssembly
                    ]
                }
            }
        };
        var request = new JitRequest("request-1", "idempotency-1", "resolution-1", new ArtifactRef($"sha256:{new string('a', 64)}"), profile.Id, new JitOptions(null, "tier0-diffable", "disabled", "coreclr-jitdisasm", "runtime-job-default"), DateTimeOffset.UtcNow.AddMinutes(1));

        var environment = RuntimeJobExecutor.CreateJitEnvironment(profile, request, "SharpLabNext.User.dll");

        Assert.Equal(@"Z:\tmp\sharplabnext-jit.asm", environment["COMPlus_JitStdOutFile"]);
        Assert.Equal(@"Z:\tmp\sharplabnext-jit.asm", environment["SHARPLABNEXT_JIT_OUTPUT_PATH"]);
        Assert.Equal("/opt/wine-coreclr", environment["WINEPREFIX"]);
        Assert.Equal("win64", environment["WINEARCH"]);
        Assert.Equal("-all", environment["WINEDEBUG"]);
        Assert.Equal("0", environment["DOTNET_EnableDiagnostics"]);
        Assert.DoesNotContain("CORECLR_ENABLE_PROFILING", environment);
        Assert.DoesNotContain("CORECLR_PROFILER_PATH", environment);
        Assert.DoesNotContain("SHARPLABNEXT_JIT_MAP_PATH", environment);
        Assert.DoesNotContain("SHARPLABNEXT_JIT_RICH_MAP_PATH", environment);
    }

    [Fact]
    public void CheckedJitEnvironmentKeepsTheBridgeParentFreeOfNativeJitOutput()
    {
        var profile = Assert.Single(ValidOptions().Profiles);
        profile.Operations = new RuntimeProfileOperations
        {
            Jit = new RuntimeJitOperationDefinition
            {
                ImplementationId = RuntimeOperationImplementationIds.CheckedJitBridge,
                SourceMappingKind = RuntimeJitSourceMappingKinds.CheckedJitDebugInfo,
                Command = new RuntimeOperationCommandDefinition
                {
                    Executable = "/opt/sharplabnext/target-dotnet/dotnet",
                    Argv =
                    [
                        "/opt/sharplabnext/SharpLabNext.CheckedJitBridge.dll",
                        "jit",
                        RuntimeOperationPlaceholders.EntryAssembly,
                        RuntimeOperationPlaceholders.MethodFilter
                    ]
                }
            }
        };
        var request = new JitRequest("request-1", "idempotency-1", "resolution-1", new ArtifactRef($"sha256:{new string('a', 64)}"), profile.Id, new JitOptions(null, "tier0-diffable", "disabled", "coreclr-jitdisasm", "runtime-job-default"), DateTimeOffset.UtcNow.AddMinutes(1));

        var environment = RuntimeJobExecutor.CreateJitEnvironment(profile, request, "SharpLabNext.User.dll");

        Assert.Equal("0", environment["DOTNET_EnableDiagnostics"]);
        Assert.Equal("0", environment["COMPlus_EnableDiagnostics"]);
        Assert.DoesNotContain("COMPlus_JitDisasm", environment);
        Assert.DoesNotContain("DOTNET_JitDisasm", environment);
        Assert.DoesNotContain("COMPlus_JitDisasmWithDebugInfo", environment);
        Assert.DoesNotContain("DOTNET_JitDisasmWithDebugInfo", environment);
        Assert.DoesNotContain("COMPlus_JitStdOutFile", environment);
        Assert.DoesNotContain("SHARPLABNEXT_JIT_OUTPUT_PATH", environment);
        Assert.DoesNotContain("SHARPLABNEXT_JIT_RESET_OUTPUT", environment);
        Assert.DoesNotContain("CORECLR_ENABLE_PROFILING", environment);
        Assert.DoesNotContain("CORECLR_PROFILER_PATH", environment);
        Assert.DoesNotContain("SHARPLABNEXT_JIT_MAP_PATH", environment);
        Assert.DoesNotContain("SHARPLABNEXT_JIT_RICH_MAP_PATH", environment);
    }

    [Fact]
    public void MonoJitEnvironmentDoesNotInjectCoreClrDiagnostics()
    {
        var profile = Assert.Single(ValidOptions().Profiles);
        profile.Container = new RuntimeContainerDefinition { IsolationKind = RuntimeContainerIsolationKinds.Standard, EnvironmentKind = RuntimeContainerEnvironmentKinds.Mono, ExecutionUser = RuntimeContainerExecutionUsers.NonRoot };
        profile.Operations = new RuntimeProfileOperations
        {
            Jit = new RuntimeJitOperationDefinition
            {
                ImplementationId = RuntimeOperationImplementationIds.MonoJitInspector,
                PathStyle = RuntimeOperationPathStyles.Unix,
                SourceMappingKind = RuntimeJitSourceMappingKinds.None,
                Command = new RuntimeOperationCommandDefinition
                {
                    Executable = "/usr/share/dotnet/dotnet",
                    Argv =
                    [
                        "/opt/sharplabnext/SharpLabNext.MonoJitInspector.dll",
                        RuntimeOperationPlaceholders.EntryAssembly,
                        RuntimeOperationPlaceholders.MethodFilter
                    ]
                }
            }
        };
        var request = new JitRequest("request-1", "idempotency-1", "resolution-1", new ArtifactRef($"sha256:{new string('a', 64)}"), profile.Id, new JitOptions(null, "tier0-diffable", "disabled", "mono-jit", "runtime-job-default"), DateTimeOffset.UtcNow.AddMinutes(1));

        var environment = RuntimeJobExecutor.CreateJitEnvironment(profile, request, "SharpLabNext.User.exe");

        Assert.Equal("0", environment["DOTNET_EnableDiagnostics"]);
        Assert.Equal("0", environment["COMPlus_EnableDiagnostics"]);
        Assert.Equal("error", environment["MONO_LOG_LEVEL"]);
        Assert.DoesNotContain("COMPlus_JitDisasm", environment);
        Assert.DoesNotContain("COMPlus_JitStdOutFile", environment);
        Assert.DoesNotContain("SHARPLABNEXT_JIT_OUTPUT_PATH", environment);
        Assert.DoesNotContain("SHARPLABNEXT_JIT_RESET_OUTPUT", environment);
        Assert.DoesNotContain("CORECLR_ENABLE_PROFILING", environment);
        Assert.DoesNotContain("CORECLR_PROFILER_PATH", environment);
    }

    [Fact]
    public void MonoRunEnvironmentDoesNotInjectCoreClrOrWineSettings()
    {
        var profile = Assert.Single(ValidOptions().Profiles);
        profile.Container.EnvironmentKind = RuntimeContainerEnvironmentKinds.Mono;

        var environment = RuntimeJobExecutor.CreateRunEnvironment(profile, RunInstrumentation.None);

        Assert.DoesNotContain("DOTNET_EnableDiagnostics", environment);
        Assert.DoesNotContain("COMPlus_EnableDiagnostics", environment);
        Assert.DoesNotContain("WINEPREFIX", environment);
        Assert.DoesNotContain("SHARPLABNEXT_CAPTURE_DIRECTORY", environment);
        Assert.Equal("none", environment["SHARPLABNEXT_INSTRUMENTATION"]);
    }

    [Fact]
    public void RuntimeEntrypointRetainsDirectPidOneReadyGateWithoutMeasurementProtocol()
    {
        var script = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "deploy", "docker", "runtime-entrypoint.sh"));

        Assert.Contains("if [ \"${SHARPLABNEXT_JIT_RESET_OUTPUT:-0}\" = \"1\" ]; then", script, StringComparison.Ordinal);
        Assert.Contains("ready=/workspace/.sharplabnext/ready", script, StringComparison.Ordinal);
        Assert.DoesNotContain("sharplabnext-runtime-measurement", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/measurement", script, StringComparison.Ordinal);
        Assert.DoesNotContain("/sys/fs/cgroup", script, StringComparison.Ordinal);
        Assert.Contains("/tmp/sharplabnext-jit.asm", script, StringComparison.Ordinal);
        Assert.Contains("/tmp/sharplabnext-jit.map", script, StringComparison.Ordinal);
        Assert.Contains("/tmp/sharplabnext-jit-rich.map", script, StringComparison.Ordinal);
        var waitIndex = script.IndexOf("while [ ! -f \"$ready\" ]", StringComparison.Ordinal);
        var cleanupIndex = script.IndexOf("rm -f", StringComparison.Ordinal);
        var execIndex = script.IndexOf("exec \"$@\"", StringComparison.Ordinal);
        Assert.True(waitIndex >= 0 && waitIndex < cleanupIndex && cleanupIndex < execIndex);
    }

    [Fact]
    public void JitSummaryMapsValidatedSectionRelativeSourceRanges()
    {
        var summary = Encoding.UTF8.GetBytes(
            """
            {
              "RuntimeVersion": "10.0.9",
              "Assembly": "SharpLabNext.User",
              "MethodFilter": null,
              "Methods": [
                {
                  "Method": "0x06000001",
                  "DisplayName": "Program.Main",
                  "Status": "prepared",
                  "Address": "0x00007FF800001000",
                  "NativeCodeSize": 12,
                  "InstructionCount": 3,
                  "MappingSource": "sequence-points",
                  "LinkedRanges": [
                    {
                      "SourceFilePath": "C:\\repo\\src\\Program.cs",
                      "SourceRange": {
                        "StartLine": 4,
                        "StartCharacter": 8,
                        "EndLine": 4,
                        "EndCharacter": 20
                      },
                      "OutputRange": {
                        "StartLine": 7,
                        "StartCharacter": 0,
                        "EndLine": 7,
                        "EndCharacter": 18
                      },
                      "Precision": "sequence-point"
                    },
                    {
                      "SourceFilePath": "Program.cs",
                      "SourceRange": {
                        "StartLine": -1,
                        "StartCharacter": 0,
                        "EndLine": 0,
                        "EndCharacter": 1
                      },
                      "OutputRange": {
                        "StartLine": 0,
                        "StartCharacter": 0,
                        "EndLine": 0,
                        "EndCharacter": 1
                      }
                    }
                  ]
                },
                {
                  "Method": "0x06000002",
                  "Status": "failed",
                  "Error": "Method preparation failed.",
                  "NativeCodeSize": 0,
                  "InstructionCount": 0,
                  "MappingSource": "none",
                  "LinkedRanges": []
                }
              ]
            }
            """);

        var method = Assert.Single(RuntimeJobExecutor.ParseJitMethods(summary));

        Assert.Equal("Program.Main", method.DisplayName);
        var linkedRange = Assert.Single(method.LinkedRanges);
        Assert.EndsWith("src/Program.cs", linkedRange.SourceFilePath, StringComparison.Ordinal);
        Assert.DoesNotContain(":", linkedRange.SourceFilePath, StringComparison.Ordinal);
        Assert.Equal(new TextRange(4, 8, 4, 20), linkedRange.SourceRange);
        Assert.Equal(new TextRange(7, 0, 7, 18), linkedRange.OutputRange);
        Assert.Equal("sequence-point", linkedRange.Precision);
    }

    [Fact]
    public async Task DockerMultiplexingCanSplitOneBase64RuntimeFrameAroundStderr()
    {
        await using var encodedLog = new MemoryStream();
        await using (var writer = new RuntimeFrameWriter(encodedLog, RuntimeFrameTransport.Base64Line))
        {
            await writer.WriteAsync(
                RuntimeFrameKind.Stdout,
                new byte[] { 0, 255, 128, 10, 13, 42 },
                TestContext.Current.CancellationToken);
        }
        var logBytes = encodedLog.ToArray();
        await using var dockerLog = new MemoryStream();
        await WriteDockerFrameAsync(dockerLog, 1, logBytes.AsMemory(0, 1));
        await WriteDockerFrameAsync(dockerLog, 2, "ignored daemon stderr"u8.ToArray());
        await WriteDockerFrameAsync(dockerLog, 1, logBytes.AsMemory(1, 7));
        await WriteDockerFrameAsync(dockerLog, 1, logBytes.AsMemory(8));
        dockerLog.Position = 0;
        await using var multiplexed = new DockerEngineClient.DockerMultiplexedReadStream(dockerLog);
        var reader = new RuntimeFrameLogReader(multiplexed);

        var decoded = await reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(decoded);
        Assert.Equal(RuntimeFrameKind.Stdout, decoded.Kind);
        Assert.Equal(new byte[] { 0, 255, 128, 10, 13, 42 }, decoded.Payload.ToArray());
        Assert.Null(await reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DockerResponseStreamDisposesResponseWhenInnerDisposeFails()
    {
        using var response = new TrackingHttpResponseMessage();
        var stream = new DockerEngineClient.DockerResponseStream(response, new ThrowingSyncDisposeStream());

        Assert.Throws<InvalidOperationException>(stream.Dispose);

        Assert.True(response.DisposeCalled);
    }

    [Fact]
    public async Task DockerResponseStreamDisposesResponseWhenInnerDisposeAsyncFails()
    {
        using var response = new TrackingHttpResponseMessage();
        var stream = new DockerEngineClient.DockerResponseStream(response, new ThrowingAsyncDisposeStream());

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await stream.DisposeAsync());

        Assert.True(response.DisposeCalled);
    }

    [Theory]
    [InlineData("anycpu", "x64", true)]
    [InlineData("AnyCPU", "arm64", true)]
    [InlineData("x64", "x64", true)]
    [InlineData("arm64", "x64", false)]
    public void RuntimeArchitectureCompatibilityNormalizesPortableArtifacts(string artifactArchitecture, string runtimeArchitecture, bool expected)
    {
        Assert.Equal(expected, RuntimeArchitectureCompatibility.IsCompatible(artifactArchitecture, runtimeArchitecture));
    }

    [Theory]
    [InlineData("completed", 0, 0, false, RunTerminalStatus.Completed)]
    [InlineData("non-zero-exit", 7, 7, false, RunTerminalStatus.NonZeroExit)]
    [InlineData("user-exception", 1, 1, false, RunTerminalStatus.UserException)]
    [InlineData("process-crash", 134, 134, false, RunTerminalStatus.ProcessCrash)]
    [InlineData("out-of-memory", 137, 137, false, RunTerminalStatus.OutOfMemory)]
    [InlineData(null, null, 139, false, RunTerminalStatus.ProcessCrash)]
    [InlineData("process-crash", 137, 137, true, RunTerminalStatus.OutOfMemory)]
    public void RunTerminalStatusPreservesCrashAndOutOfMemoryIdentity(string? reportedStatus, int? reportedExitCode, long containerExitCode, bool oomKilled, RunTerminalStatus expected)
    {
        var actual = RuntimeJobExecutor.ClassifyRunStatus(reportedStatus, reportedExitCode, new RuntimeContainerExit(containerExitCode, oomKilled, null));

        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("completed", 0, false, 1, false, JitTerminalStatus.Completed)]
    [InlineData("no-matching-methods", 2, false, 0, false, JitTerminalStatus.NoMatchingMethods)]
    [InlineData("inspection-failed", 1, false, 0, false, JitTerminalStatus.InspectionFailed)]
    [InlineData(null, 134, false, 0, false, JitTerminalStatus.ProcessCrash)]
    [InlineData("out-of-memory", 137, false, 0, false, JitTerminalStatus.OutOfMemory)]
    [InlineData(null, 137, true, 0, false, JitTerminalStatus.OutOfMemory)]
    [InlineData("completed", 0, false, 1, true, JitTerminalStatus.OutputLimitExceeded)]
    public void JitTerminalStatusPreservesCrashAndResourceIdentity(string? reportedStatus, long containerExitCode, bool oomKilled, int methodCount, bool outputTruncated, JitTerminalStatus expected)
    {
        var actual = RuntimeJobExecutor.ClassifyJitStatus(reportedStatus, new RuntimeContainerExit(containerExitCode, oomKilled, null), methodCount, outputTruncated);

        Assert.Equal(expected, actual);
    }

    private static RuntimeSupervisorOptions ValidOptions() => new()
    {
        DockerSocketPath = "/var/run/docker.sock",
        DockerApiVersion = "v1.47",
        ArtifactStoreBaseAddress = "http://artifact-store:8080",
        RequireDigestPinnedImages = false,
        Profiles =
        [
            new RuntimeProfileOptions
            {
                Id = "dotnet-10-linux-x64",
                Image = "sharplabnext/runtime-dotnet10:content",
                RuntimeVersion = "10.0.9",
                JitVersion = "10.0.9",
                RuntimeImageId = "test-image-id",
                AcceptedArtifactFormats = ["dotnet-managed-pe-v1"],
                AcceptedFrameworks =
                [
                    new RuntimeFrameworkCompatibilityDefinition { Name = "Microsoft.NETCore.App", ExactVersion = "10.0.9" }
                ],
                Capabilities = ["run", "jit-asm"],
                AllowedSecurityPolicyIds = ["runtime-job-default"],
                Container = new RuntimeContainerDefinition { ExecutionUser = RuntimeContainerExecutionUsers.NonRoot },
                Operations = new RuntimeProfileOperations
                {
                    Run = new RuntimeRunOperationDefinition { ImplementationId = RuntimeOperationImplementationIds.Runner, Command = new RuntimeOperationCommandDefinition { Executable = "/usr/share/dotnet/dotnet", Argv = ["/opt/sharplabnext/SharpLabNext.Runner.dll", RuntimeOperationPlaceholders.EntryAssembly, "--", RuntimeOperationPlaceholders.Arguments] } },
                    Jit = new RuntimeJitOperationDefinition { ImplementationId = RuntimeOperationImplementationIds.JitInspector, SourceMappingKind = RuntimeJitSourceMappingKinds.LinuxProfiler, ProfilerPath = "/opt/sharplabnext/SharpLabNext.JitProfiler.so", Command = new RuntimeOperationCommandDefinition { Executable = "/usr/share/dotnet/dotnet", Argv = ["/opt/sharplabnext/SharpLabNext.JitInspector.dll", RuntimeOperationPlaceholders.EntryAssembly, RuntimeOperationPlaceholders.MethodFilter] } }
                }
            }
        ],
        SecurityPolicies = [new RuntimeSecurityPolicyOptions()]
    };

    private static RuntimeProfileOptions WineRuntimeProfile() => new()
    {
        Id = "wine-netfx48-linux-x64",
        Image = "sharplabnext/runtime-wine-netfx48:content",
        Family = "netfx-clr-wine",
        RuntimeVersion = "wine-9.0+netfx48",
        RuntimeImageId = "test-image-id",
        JitVersion = "not-supported",
        Rid = "linux-x64",
        Architecture = "x64",
        AcceptedArtifactFormats =
        [
            "dotnet-framework-managed-pe-v1",
            "dotnet-framework-mixed-pe-v1"
        ],
        AcceptedFrameworks =
        [
            new RuntimeFrameworkCompatibilityDefinition { Name = ".NETFramework", ExactVersion = "4.8" }
        ],
        Capabilities = ["run"],
        ProvidedRuntimeFeatureTags = ["runtime.netfx48-wine"],
        AllowedSecurityPolicyIds = ["runtime-job-wine-netfx"],
        Container = new RuntimeContainerDefinition { IsolationKind = RuntimeContainerIsolationKinds.Wine, EnvironmentKind = RuntimeContainerEnvironmentKinds.Wine, ExecutionUser = RuntimeContainerExecutionUsers.Root, WinePrefixPath = "/opt/wine-dotnet" },
    };

    private static RuntimeProfileOptions JSharpWineRuntimeProfile() => new()
    {
        Id = "wine-jsharp20-linux-x64",
        Image = "sharplabnext/runtime-wine-jsharp20:content",
        Family = "netfx-clr-wine",
        RuntimeVersion = "wine-9.0+clr2+jsharp-2.0.50727.937",
        RuntimeImageId = "test-image-id",
        JitVersion = "not-supported",
        Rid = "linux-x64",
        Architecture = "x64",
        AcceptedArtifactFormats = ["dotnet-framework-managed-pe-v1"],
        AcceptedFrameworks =
        [
            new RuntimeFrameworkCompatibilityDefinition { Name = ".NETFramework", ExactVersion = "2.0" }
        ],
        Capabilities = ["run"],
        ProvidedRuntimeFeatureTags = ["runtime.jsharp20-wine"],
        RequiredArtifactRuntimeFeatureTags = ["runtime.jsharp20-wine"],
        AllowedSecurityPolicyIds = ["runtime-job-wine-jsharp20"],
        Container = new RuntimeContainerDefinition { IsolationKind = RuntimeContainerIsolationKinds.Wine, EnvironmentKind = RuntimeContainerEnvironmentKinds.Wine, ExecutionUser = RuntimeContainerExecutionUsers.Root, WinePrefixPath = "/opt/wine-jsharp20" },
    };

    private static RuntimeProfileOptions WineNetFx20RuntimeProfile() => new()
    {
        Id = "wine-netfx20-linux-x64",
        Image = "sharplabnext/runtime-wine-netfx20:content",
        Family = "netfx-clr-wine",
        RuntimeVersion = "2.0",
        RuntimeImageId = "test-image-id",
        JitVersion = "not-supported",
        Rid = "linux-x64",
        Architecture = "x64",
        AcceptedArtifactFormats = ["dotnet-framework-managed-pe-v1"],
        AcceptedFrameworks =
        [
            new RuntimeFrameworkCompatibilityDefinition { Name = ".NETFramework", ExactVersion = "2.0" }
        ],
        Capabilities = ["run"],
        AllowedSecurityPolicyIds = ["runtime-job-wine-netfx"],
        Container = new RuntimeContainerDefinition { IsolationKind = RuntimeContainerIsolationKinds.Wine, EnvironmentKind = RuntimeContainerEnvironmentKinds.Wine, ExecutionUser = RuntimeContainerExecutionUsers.Root, WinePrefixPath = "/opt/wine-netfx-clr2" },
    };

    private static ArtifactManifest JSharpManifest()
    {
        var artifactRef = new ArtifactRef($"sha256:{new string('c', 64)}");
        return new ArtifactManifest(
            1,
            artifactRef,
            new ArtifactProducer("release", "jsharp", "vjc-jsharp20", "2.0.50727.937", null, $"sha256:{new string('d', 64)}"),
            "jsharp20-ref",
            "net20",
            "dotnet-framework-managed-pe-v1",
            new ArtifactRuntimeRequirement("netfx-clr-wine", [new FrameworkRequirement(".NETFramework", "2.0")], "x64", ["runtime.jsharp20-wine"]),
            [],
            BuildOutputKind.Console,
            "SharpLabNext.User.exe",
            "Program::main",
            []);
    }

    private const string TestLauncherId = "test-launcher-v1";

    private static RuntimeLauncherDefinition TestRuntimeLauncher(string entry, string? workingDirectory) => new()
    {
        Id = TestLauncherId,
        Entry = entry,
        WorkingDirectory = workingDirectory,
        Arguments = ["--image", "{file:program.image}"],
        Files = [new() { Role = ArtifactFileRoles.ProcessorAssembly, Path = "program.image" }, new() { Role = ArtifactFileRoles.RuntimeAsset, Path = "win/runtime.dll" }]
    };

    private static ArtifactManifest LauncherManifest() => Manifest(new Dictionary<string, string>(StringComparer.Ordinal) { [ArtifactRuntimeLaunchers.MetadataKey] = TestLauncherId }, derived: false) with
    {
        EntryAssembly = "runtime.dll",
        MetadataFeatureTags = [ArtifactRuntimeLaunchers.Tag(TestLauncherId)],
        Files =
        [
            new(ArtifactFileRoles.PrimaryAssembly, "runtime.dll", 1, "sha256:runtime"),
            new(ArtifactFileRoles.ProcessorAssembly, "program.image", 1, "sha256:image"),
            new(ArtifactFileRoles.RuntimeAsset, "win/runtime.dll", 1, "sha256:win-runtime")
        ]
    };

    private static SharpLabNext.Artifacts.Contracts.ArtifactManifest Manifest(IReadOnlyDictionary<string, string>? metadata, bool derived)
    {
        var artifactRef = new ArtifactRef($"sha256:{new string('a', 64)}");
        return new SharpLabNext.Artifacts.Contracts.ArtifactManifest(
            1,
            artifactRef,
            new SharpLabNext.Artifacts.Contracts.ArtifactProducer("release", "csharp", "roslyn-stable", "1.0.0", null, "image"),
            "net10-ref",
            "net10.0",
            "dotnet-managed-pe-v1",
            new SharpLabNext.Artifacts.Contracts.ArtifactRuntimeRequirement("coreclr", [], "anycpu", []),
            [],
            BuildOutputKind.Console,
            "app.dll",
            "Program.Main",
            [],
            derived
                ? new SharpLabNext.Artifacts.Contracts.ArtifactDerivation(artifactRef, "artifacts-default", "1.0.0", $"sha256:{new string('b', 64)}") : null,
            metadata);
    }

    private static DockerEngineClient CreateDockerClient(HttpMessageHandler handler)
    {
        var root = FindRepositoryRoot();
        var sandbox = RuntimeSandboxPolicy.Load(
            new RuntimeSandboxOptions { SeccompProfilePath = Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "security", "runtime-job-seccomp.v1.json") },
            root);
        return new DockerEngineClient(ValidOptions(), sandbox, handler);
    }

    private static HttpResponseMessage CreateArchiveResponse(byte[] archive) =>
        new(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(archive)
        };

    private static byte[] CreateDockerMultiplexedFrame(byte streamType, byte[] payload)
    {
        var frame = new byte[8 + payload.Length];
        frame[0] = streamType;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), payload.Length);
        payload.CopyTo(frame.AsSpan(8));
        return frame;
    }

    private static async Task<TarEntrySnapshot> ReadSingleTarEntryAsync(byte[] archive, CancellationToken cancellationToken)
    {
        await using var stream = new MemoryStream(archive, writable: false);
        using var reader = new TarReader(stream, leaveOpen: true);
        var entry = await reader.GetNextEntryAsync(copyData: true, cancellationToken) ?? throw new InvalidOperationException("The archive did not contain an entry.");
        using var payload = new MemoryStream();
        if (entry.DataStream is not null)
            await entry.DataStream.CopyToAsync(payload, cancellationToken);
        Assert.Null(await reader.GetNextEntryAsync(copyData: false, cancellationToken));
        return new TarEntrySnapshot(entry.Name, payload.ToArray(), entry.Uid, entry.Gid, entry.Mode);
    }

    private static byte[] CreateRuntimeMeasurementArchive(string expectedName, byte[] payload, string scenario = "valid")
    {
        var entryName = scenario == "wrong-name" ? "completion-unexpected" : expectedName;
        var entryType = scenario switch
        {
            "symbolic-link" => TarEntryType.SymbolicLink,
            "hard-link" => TarEntryType.HardLink,
            _ => TarEntryType.RegularFile
        };
        var entryPayload = scenario switch
        {
            "empty" => [],
            "oversized" => new byte[513],
            _ => payload
        };
        var uid = scenario == "wrong-uid" ? 1655 : 1654;
        var gid = scenario == "wrong-gid" ? 1655 : 1654;
        var mode = scenario == "wrong-mode"
            ? UnixFileMode.UserRead | UnixFileMode.GroupRead : UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using var archive = new MemoryStream();
        using (var writer = new TarWriter(archive, leaveOpen: true))
        {
            WriteRuntimeMeasurementEntry(writer, entryName, entryPayload, entryType, uid, gid, mode);
            if (scenario == "duplicate")
                WriteRuntimeMeasurementEntry(writer, expectedName, payload, TarEntryType.RegularFile, 1654, 1654, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            else if (scenario == "additional")
            {
                WriteRuntimeMeasurementEntry(writer, "unexpected", "unexpected"u8.ToArray(), TarEntryType.RegularFile, 1654, 1654, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        return archive.ToArray();
    }

    private sealed record TarEntrySnapshot(string Name, byte[] Payload, long Uid, long Gid, UnixFileMode Mode);

    private static void WriteRuntimeMeasurementEntry(TarWriter writer, string name, byte[] payload, TarEntryType entryType, int uid, int gid, UnixFileMode mode)
    {
        using var data = entryType == TarEntryType.RegularFile
            ? new MemoryStream(payload, writable: false) : null;
        var entry = new PaxTarEntry(entryType, name)
        {
            Gid = gid,
            Uid = uid,
            Mode = mode,
            ModificationTime = DateTimeOffset.UnixEpoch
        };
        if (data is not null)
            entry.DataStream = data;
        else
            entry.LinkName = "target";
        writer.WriteEntry(entry);
    }

    private static byte[] CreateRuntimeMeasurementPayload(string header, string cgroupKind, string? peakMemoryBytes = null, string token = RuntimeMeasurementToken, string targetContainerId = RuntimeTargetContainerId) => Encoding.ASCII.GetBytes($"{header}\n{token}\n{targetContainerId}\n{cgroupKind}\n" + (peakMemoryBytes is null ? string.Empty : $"{peakMemoryBytes}\n"));

    private static byte[] CreateInvalidRuntimeMeasurementPayload(string scenario)
    {
        var canonical = Encoding.ASCII.GetString(CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", "cgroup-v2", peakMemoryBytes: "8192"));
        return scenario switch
        {
            "wrong-token" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", "cgroup-v2", peakMemoryBytes: "8192", token: new string('f', 32)),
            "wrong-target" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", "cgroup-v2", peakMemoryBytes: "8192", targetContainerId: new string('e', 64)),
            "wrong-header" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-v1", "cgroup-v2", peakMemoryBytes: "8192"),
            "wrong-cgroup" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", "cgroup-v3", peakMemoryBytes: "8192"),
            "zero-peak" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", "cgroup-v2", peakMemoryBytes: "0"),
            "leading-zero-peak" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", "cgroup-v2", peakMemoryBytes: "08192"),
            "overflow-peak" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", "cgroup-v2", peakMemoryBytes: "9223372036854775808"),
            "crlf" => Encoding.ASCII.GetBytes(canonical.Replace("\n", "\r\n", StringComparison.Ordinal)),
            "missing-final-lf" => Encoding.ASCII.GetBytes(canonical[..^1]),
            "extra-line" => Encoding.ASCII.GetBytes(canonical + "extra\n"),
            "non-ascii" => Encoding.UTF8.GetBytes('\u00e9' + canonical[1..]),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
        };
    }

    private static byte[] CreateInvalidRuntimeMeasurementArmedPayload(string scenario) =>
        scenario switch
        {
            "wrong-token" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-armed-v1", "cgroup-v2", token: new string('f', 32)),
            "wrong-target" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-armed-v1", "cgroup-v2", targetContainerId: new string('e', 64)),
            "wrong-header" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-v1", "cgroup-v2"),
            "wrong-cgroup" => CreateRuntimeMeasurementPayload("sharplabnext-runtime-measurement-sidecar-armed-v1", "cgroup-v3"),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
        };

    private static async Task<byte[]> CreateRuntimeFramesAsync(params (RuntimeFrameKind Kind, byte[] Payload)[] frames)
    {
        await using var stream = new MemoryStream();
        await using var writer = new RuntimeFrameWriter(stream, RuntimeFrameTransport.Base64Line);
        foreach (var (kind, payload) in frames)
            await writer.WriteAsync(kind, payload, TestContext.Current.CancellationToken);
        return stream.ToArray();
    }

    private static async Task<byte[]> CompletedRunFramesAsync()
    {
        await using var stream = new MemoryStream();
        await using var writer = new RuntimeFrameWriter(stream, RuntimeFrameTransport.Base64Line);
        await writer.WriteAsync(
            RuntimeFrameKind.Exit,
            """{"Status":"completed","ExitCode":0,"ElapsedMilliseconds":1}"""u8.ToArray(),
            TestContext.Current.CancellationToken);
        return stream.ToArray();
    }

    private static async Task<byte[]> CompletedJitFramesAsync(int sequencePointRangeCount)
    {
        var linkedRanges = Enumerable.Range(0, sequencePointRangeCount).Select(static index => new { SourceFilePath = "Program.cs", SourceRange = new { StartLine = index + 1, StartCharacter = 4, EndLine = index + 1, EndCharacter = 12 }, OutputRange = new { StartLine = index + 1, StartCharacter = 0, EndLine = index + 1, EndCharacter = 8 }, Precision = "sequence-point" }).ToArray();
        var summary = RuntimeStructuredPayloadCodec.Serialize(new
        {
            RuntimeVersion = "10.0.9",
            Assembly = "SharpLabNext.User",
            MethodFilter = "Program.Main",
            Methods = new[]
            {
                new { Method = "0x06000001", DisplayName = "Program.Main", Status = "prepared", Address = "0x00007FF800001000", Error = (string?)null, NativeCodeSize = 16, InstructionCount = 4, LinkedRanges = linkedRanges, MappingSource = sequencePointRangeCount > 0 ? "sequence-points" : "none" }
            }
        });

        await using var stream = new MemoryStream();
        await using var writer = new RuntimeFrameWriter(stream, RuntimeFrameTransport.Base64Line);
        await writer.WriteAsync(RuntimeFrameKind.JitAssembly, "Program.Main():\n    ret\n"u8.ToArray(), TestContext.Current.CancellationToken);
        await writer.WriteAsync(RuntimeFrameKind.JitSummary, summary, TestContext.Current.CancellationToken);
        await writer.WriteAsync(
            RuntimeFrameKind.Exit,
            """{"Status":"completed","ExitCode":0,"ElapsedMilliseconds":1}"""u8.ToArray(),
            TestContext.Current.CancellationToken);
        return stream.ToArray();
    }

    private static (RuntimeSessionRegistry Sessions, RuntimeSessionRequest Request) CreateRuntimeSessionFixture(SessionDockerClient fakeDocker, string sessionId, bool sessionReuseEnabled = true)
    {
        var root = FindRepositoryRoot();
        var options = ValidOptions();
        options.SessionReuseEnabled = sessionReuseEnabled;
        var sandbox = RuntimeSandboxPolicy.Load(
            new RuntimeSandboxOptions { SeccompProfilePath = Path.Combine(root, "src", "Supervisor", "SharpLabNext.RuntimeSupervisor", "security", "runtime-job-seccomp.v1.json") },
            root);
        var sessions = new RuntimeSessionRegistry(fakeDocker, Options.Create(options), sandbox, NullLogger<RuntimeSessionRegistry>.Instance);
        var request = new RuntimeSessionRequest(
            sessionId,
            "release-1",
            "runtime-image:test",
            ["dotnet", "/opt/sharplabnext/SharpLabNext.Runner.dll", "app.dll"],
            new Dictionary<string, string>(StringComparer.Ordinal) { ["MODE"] = "run" },
            options.SecurityPolicies[0],
            RuntimeContainerIsolationKind.Standard,
            WinePrefixPath: null,
            options.ContainerLabel,
            options.ResourceScope);
        return (sessions, request);
    }

    private static async Task WriteDockerFrameAsync(Stream destination, byte streamKind, ReadOnlyMemory<byte> payload)
    {
        var header = new byte[8];
        header[0] = streamKind;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), payload.Length);
        await destination.WriteAsync(header, TestContext.Current.CancellationToken);
        await destination.WriteAsync(payload, TestContext.Current.CancellationToken);
    }

    private static async Task<OperationState> WaitForTerminalAsync(OperationStore operations, string operationId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var state = operations.Get(operationId) ?? throw new InvalidOperationException("Runtime operation was not found.");
            if (state.Status is OperationStatus.Completed or OperationStatus.Failed or OperationStatus.Cancelled)
                return state;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("Runtime operation did not become terminal.");
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "SharpLabNext.slnx")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new InvalidOperationException("Repository root was not found.");
    }

    private sealed record RecordedDockerRequest(HttpMethod Method, string Path, string? Body, string? ContentType, byte[]? BodyBytes = null);

    private sealed class RecordingDockerHandler : HttpMessageHandler
    {
        public const string ContainerId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        public List<RecordedDockerRequest> Requests { get; } = [];

        public HttpStatusCode ArchiveStatusCode { get; set; } = HttpStatusCode.OK;

        public HttpStatusCode StopStatusCode { get; set; } = HttpStatusCode.NoContent;

        public string? StatsPayload { get; set; }

        public string? StatsOneShotPayload { get; set; }

        public string? ImageInspectionPayload { get; set; }

        public Queue<HttpResponseMessage> ArchiveReadResponses { get; } = new();

        public Queue<string> CreateContainerIds { get; } = new();

        public Queue<byte[]> ExecStartResponses { get; } = new();

        public int ExecExitCode { get; set; }

        public string? ManagedContainersPayload { get; set; }

        public string? ManagedVolumesPayload { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var bodyBytes = request.Content is null
                ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var body = bodyBytes is null ? null : Encoding.UTF8.GetString(bodyBytes);
            Requests.Add(new RecordedDockerRequest(request.Method, request.RequestUri!.PathAndQuery, body, request.Content?.Headers.ContentType?.MediaType, bodyBytes));

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/volumes/create", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{}") };
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/containers/create", StringComparison.Ordinal))
            {
                var id = CreateContainerIds.Count > 0 ? CreateContainerIds.Dequeue() : ContainerId;
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"Id\":\"{id}\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/attach", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(CreateDockerMultiplexedFrame(1, "runtime output"u8.ToArray()))
                };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.Contains("/exec/", StringComparison.Ordinal) && request.RequestUri.AbsolutePath.EndsWith("/start", StringComparison.Ordinal))
            {
                var payload = ExecStartResponses.Count > 0
                    ? ExecStartResponses.Dequeue() : ""u8.ToArray();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(payload)
                };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/exec", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"Id\":\"{RuntimeExecId}\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.Contains("/exec/", StringComparison.Ordinal) && request.RequestUri.AbsolutePath.EndsWith("/json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"ID\":\"{RuntimeExecId}\",\"Running\":false,\"ExitCode\":{ExecExitCode}}}", Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/json", StringComparison.Ordinal) && request.RequestUri.AbsolutePath.Contains("/containers/", StringComparison.Ordinal) && !request.RequestUri.AbsolutePath.EndsWith("/containers/json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"Id\":\"{ContainerId}\",\"State\":{{\"Running\":true,\"Pid\":4242}}}}", Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/start", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/stop", StringComparison.Ordinal))
                return new HttpResponseMessage(StopStatusCode);
            if (request.Method == HttpMethod.Put && request.RequestUri.AbsolutePath.EndsWith("/archive", StringComparison.Ordinal))
                return new HttpResponseMessage(ArchiveStatusCode);
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/archive", StringComparison.Ordinal))
            {
                return ArchiveReadResponses.Count > 0
                    ? ArchiveReadResponses.Dequeue() : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v1.47/containers/json")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ManagedContainersPayload ?? "[]", Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/v1.47/volumes")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ManagedVolumesPayload ?? "{\"Volumes\":[]}", Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.EndsWith("/stats", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(request.RequestUri.Query.Contains("one-shot=true", StringComparison.Ordinal) ? StatsOneShotPayload ?? StatsPayload ?? throw new InvalidOperationException("No Docker stats fixture was configured.") : StatsPayload ?? throw new InvalidOperationException("No Docker stats fixture was configured."), Encoding.UTF8, "application/json")
                };
            }
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.Contains("/images/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ImageInspectionPayload ?? throw new InvalidOperationException("No Docker image fixture was configured."), Encoding.UTF8, "application/json")
                };
            }

            throw new InvalidOperationException($"Unexpected Docker request: {request.Method} {request.RequestUri.PathAndQuery}");
        }
    }

    private sealed class TrackingHttpResponseMessage : HttpResponseMessage
    {
        public bool DisposeCalled { get; private set; }

        protected override void Dispose(bool disposing)
        {
            DisposeCalled = true;
            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingSyncDisposeStream : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                throw new InvalidOperationException("Expected inner stream disposal failure.");
            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingAsyncDisposeStream : MemoryStream
    {
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            throw new InvalidOperationException("Expected inner stream disposal failure.");
        }
    }

    private sealed class RuntimeArtifactStoreClient(ArtifactBundleDescriptor descriptor) : IArtifactStoreClient
    {
        public ArtifactBundleDescriptor Descriptor { get; } = descriptor;

        public List<ContentRef> PublishedContentRefs { get; } = [];

        public bool FailLeaseRelease { get; set; }

        public Task<ArtifactBundleDescriptor?> GetArtifactAsync(ArtifactRef artifactRef, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(Descriptor.Manifest.ArtifactId, artifactRef);
            return Task.FromResult<ArtifactBundleDescriptor?>(Descriptor);
        }

        public Task<ArtifactLeaseResponse> AcquireLeaseAsync(ArtifactRef artifactRef, string owner, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new ArtifactLeaseResponse("lease-runtime-session-test", artifactRef, owner, DateTimeOffset.UtcNow.Add(duration)));
        }

        public Task ReleaseLeaseAsync(string leaseToken, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("lease-runtime-session-test", leaseToken);
            return FailLeaseRelease
                ? Task.FromException(new HttpRequestException("Lease release failed.")) : Task.CompletedTask;
        }

        public async Task<PutContentResponse> PutContentAsync(ContentRef contentRef, Stream content, long? declaredSize = null, TimeSpan? timeToLive = null, CancellationToken cancellationToken = default)
        {
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, cancellationToken);
            Assert.Equal(declaredSize, copy.Length);
            Assert.Equal(contentRef, ContentIdentity.Compute(copy.ToArray()));
            PublishedContentRefs.Add(contentRef);
            return new PutContentResponse(contentRef, copy.Length, DateTimeOffset.UtcNow.Add(timeToLive ?? TimeSpan.FromHours(1)), AlreadyExisted: false);
        }
        public Task<ArtifactContentResponse> OpenContentReadAsync(ContentRef contentRef, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PutArtifactResponse> PutArtifactAsync(ArtifactManifest manifest, IReadOnlyList<ArtifactFileUpload> files, TimeSpan? timeToLive = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ArtifactContentResponse> OpenArtifactFileReadAsync(ArtifactRef artifactRef, string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ArtifactLeaseResponse> RenewLeaseAsync(string leaseToken, TimeSpan duration, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GarbageCollectionResponse> CollectGarbageAsync(int maxArtifacts = 1000, int maxContents = 5000, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SessionDockerClient : IDockerEngineClient
    {
        private readonly HashSet<string> _attachedContainers = new(StringComparer.Ordinal);
        private TaskCompletionSource<RuntimeContainerExit>? _measuredTargetExit;
        private TaskCompletionSource<RuntimeContainerExit>? _measurementSidecarExit;
        private string? _measurementToken;

        public int RuntimeContainerCreates { get; private set; }

        public List<RuntimeContainerSpec> CreatedSpecs { get; } = [];

        public List<string> UploadedArchives { get; } = [];

        public List<string> UploadDestinations { get; } = [];

        public List<string> StartedContainers { get; } = [];

        public List<string> KilledContainers { get; } = [];

        public List<string> StoppedContainers { get; } = [];

        public List<string> WorkspaceLifecycle { get; } = [];

        public List<string> RemovedContainers { get; } = [];

        public List<string> RemovedVolumes { get; } = [];

        public List<string> RemoveContainerAttempts { get; } = [];

        public List<string> CleanupLifecycle { get; } = [];

        public List<string> ResourceMonitorStarts { get; } = [];

        public List<string> ResourceMonitorStops { get; } = [];

        public List<string> ResourceMonitorDisposals { get; } = [];

        public List<string> RuntimeLifecycle { get; } = [];

        public List<bool> MeasurementControlRequests { get; } = [];

        public List<RuntimeMeasurementSidecarSpec> MeasurementSidecarSpecs { get; } = [];

        public List<(string ContainerId, RuntimeExecSpec Spec)> ContainerExecSpecs { get; } = [];

        public List<(string SidecarId, string Token, string TargetId, RuntimeMeasurementSignalKind Kind)>
            MeasurementSignals { get; } = [];

        public Exception? NextUploadArchiveException { get; set; }

        public Action? BeforeNextUploadArchive { get; set; }

        public Exception? NextStartContainerException { get; set; }

        public Exception? NextKillContainerException { get; set; }

        public Exception? NextStopContainerException { get; set; }

        public Exception? NextWaitContainerException { get; set; }

        public RuntimeContainerExit? NextWaitContainerExit { get; set; }

        public Exception? NextRemoveContainerException { get; set; }

        public Exception? NextResourceMonitorStartException { get; set; }

        public Exception? NextResourceMonitorFirstSampleException { get; set; }

        public Exception? NextResourceMonitorStopException { get; set; }

        public Exception? NextRuntimeMeasurementException { get; set; }

        public Exception? NextRuntimeMeasurementArmedException { get; set; }

        public Exception? NextContainerExecException { get; set; }

        public Exception? NextContainerExecStartException { get; set; }

        public Exception? NextContainerExecInspectException { get; set; }

        public Exception? NextSidecarStartException { get; set; }

        public bool TargetExitsBeforeBaseline { get; set; }

        public bool TargetExitsDuringExec { get; set; }

        public bool SidecarExitsBeforeArmed { get; set; }

        public bool SidecarExitsDuringExec { get; set; }

        public bool SidecarExitsBeforeCompletion { get; set; }

        public bool SuppressPostCompletionSample { get; set; }

        public bool BlockResourceMonitorAttachUntilCancellation { get; set; }

        public bool BlockResourceMonitorFirstSampleUntilCancellation { get; set; }

        public TaskCompletionSource ResourceMonitorAttachEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ResourceMonitorFirstSampleEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RuntimeContainerResourceUsage ResourceUsage { get; set; } = new(4096, 1);

        public RuntimeContainerMeasurement RuntimeMeasurement { get; set; } = new("cgroup-v2", 8192);

        public RuntimeContainerExecInspection ExecInspection { get; set; } =
            new(RuntimeExecId, Running: false, ExitCode: 0);

        public Queue<RuntimeRunningContainerInspection> RunningInspections { get; } = new();

        public RuntimeContainerExit MeasuredKeeperStopExit { get; set; } = new(143, false, null);

        public RuntimeContainerExit MeasurementSidecarExit { get; set; } = new(0, false, null);

        public byte[] ContainerLogBytes { get; set; } = [];

        public bool FailRuntimeContainerRemoval { get; set; }

        public RuntimeImageInspection? ImageInspection { get; set; }

        public RuntimeImageInspection? MeasurementHelperImageInspection { get; set; }

        public string? RuntimeImageReference { get; set; }

        public string? MeasurementHelperImageReference { get; set; }

        public string MeasurementHelperContentSha256 { get; set; } =
            RuntimeMeasurementHelperContract.ContentSha256;

        public Task<bool> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<RuntimeImageInspection> InspectImageAsync(string immutableReference, CancellationToken cancellationToken = default)
        {
            if (StringComparer.Ordinal.Equals(immutableReference, MeasurementHelperImageReference))
            {
                return Task.FromResult(MeasurementHelperImageInspection ?? new RuntimeImageInspection(
                    immutableReference,
                    RuntimeMeasurementHelperImageId,
                    128L * 1024 * 1024,
                    "linux",
                    "amd64",
                    [immutableReference],
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["org.opencontainers.image.revision"] = RuntimePreflightSourceRevision,
                        ["io.sharplabnext.source.revision"] = RuntimePreflightSourceRevision
                    }));
            }

            Assert.True(RuntimeImageReference is null || StringComparer.Ordinal.Equals(immutableReference, RuntimeImageReference));
            return Task.FromResult(ImageInspection ?? new RuntimeImageInspection(
                immutableReference,
                $"sha256:{new string('a', 64)}",
                536870912,
                "linux",
                "amd64",
                [immutableReference],
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["org.opencontainers.image.revision"] = RuntimePreflightSourceRevision,
                    ["io.sharplabnext.source.revision"] = RuntimePreflightSourceRevision
                },
                ["/opt/sharplabnext/runtime-entrypoint.sh"]));
        }

        public Task<IReadOnlyList<RuntimeImageFileInspection>> InspectImageFilesAsync(string imageId, IReadOnlyList<RuntimeImageFileRequest> requestedFiles, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<RuntimeImageFileInspection>>(
                requestedFiles.Select(file =>
                {
                    var digest = StringComparer.Ordinal.Equals(file.Path, RuntimeMeasurementHelperContract.Entrypoint)
                        ? MeasurementHelperContentSha256 : $"sha256:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(file.Path)))}";
                    return new RuntimeImageFileInspection(file.Role, file.Path, digest, 10_365, "script", "shell");
                }).ToArray());
        }

        public Task<string> CreateContainerAsync(RuntimeContainerSpec spec, CancellationToken cancellationToken = default)
        {
            RuntimeContainerCreates++;
            CreatedSpecs.Add(spec);
            if (spec.Entrypoint is not null)
            {
                Assert.Equal(["/bin/sh", "-c"], spec.Entrypoint);
                _measuredTargetExit = new(TaskCreationOptions.RunContinuationsAsynchronously);
                RuntimeLifecycle.Add($"create-target:{RuntimeTargetContainerId}");
                return Task.FromResult(RuntimeTargetContainerId);
            }
            return Task.FromResult($"runtime-{RuntimeContainerCreates}");
        }

        public async Task<RuntimeWorkspaceMaterialization> MaterializeWorkspaceAsync(string jobId, string releaseId, string image, Stream archive, RuntimeSecurityPolicyOptions securityPolicy, RuntimeContainerIsolationKind isolationKind, string managementLabel, string resourceScope, bool createMeasurementControl = false, CancellationToken cancellationToken = default)
        {
            MeasurementControlRequests.Add(createMeasurementControl);
            StartedContainers.Add("materializer-1");
            WorkspaceLifecycle.Add("start:materializer-1");
            UploadDestinations.Add("/workspace");
            await RecordArchiveAsync(archive, cancellationToken);
            return new RuntimeWorkspaceMaterialization("workspace-1", "materializer-1", createMeasurementControl ? "measurement-1" : null);
        }

        public Task UploadArchiveAsync(string containerId, Stream archive, string destinationPath = "/workspace", CancellationToken cancellationToken = default)
        {
            UploadDestinations.Add(destinationPath);
            RuntimeLifecycle.Add($"upload:{containerId}");
            var beforeUpload = BeforeNextUploadArchive;
            BeforeNextUploadArchive = null;
            beforeUpload?.Invoke();
            var exception = NextUploadArchiveException;
            NextUploadArchiveException = null;
            return exception is null
                ? RecordArchiveAsync(archive, cancellationToken) : Task.FromException(exception);
        }

        public Task<RuntimeRunningContainerInspection> InspectRunningContainerAsync(string containerId, CancellationToken cancellationToken = default)
        {
            Assert.Equal(RuntimeTargetContainerId, containerId);
            RuntimeLifecycle.Add($"inspect-target:{containerId}");
            return Task.FromResult(RunningInspections.Count > 0 ? RunningInspections.Dequeue() : new RuntimeRunningContainerInspection(containerId, 4242, Running: true));
        }

        public Task<string> CreateRuntimeMeasurementSidecarAsync(RuntimeMeasurementSidecarSpec spec, CancellationToken cancellationToken = default)
        {
            Assert.Equal(RuntimeTargetContainerId, spec.TargetContainerId);
            Assert.Equal(4242, spec.TargetHostPid);
            Assert.Equal("measurement-1", spec.MeasurementVolumeName);
            Assert.Equal(RuntimeMeasurementHelperImageId, spec.Image);
            Assert.Matches("^[0-9a-f]{32}$", spec.Token);
            _measurementToken = spec.Token;
            _measurementSidecarExit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            MeasurementSidecarSpecs.Add(spec);
            RuntimeLifecycle.Add($"create-sidecar:{RuntimeMeasurementSidecarId}");
            return Task.FromResult(RuntimeMeasurementSidecarId);
        }

        public Task<string> CreateContainerExecAsync(string containerId, RuntimeExecSpec spec, CancellationToken cancellationToken = default)
        {
            Assert.Equal(RuntimeTargetContainerId, containerId);
            ContainerExecSpecs.Add((containerId, spec));
            RuntimeLifecycle.Add($"create-exec:{RuntimeExecId}");
            var exception = NextContainerExecException;
            NextContainerExecException = null;
            return exception is null
                ? Task.FromResult(RuntimeExecId) : Task.FromException<string>(exception);
        }

        public Task<Stream> StartContainerExecAsync(string execId, CancellationToken cancellationToken = default)
        {
            Assert.Equal(RuntimeExecId, execId);
            RuntimeLifecycle.Add($"start-exec:{execId}");
            if (TargetExitsDuringExec)
                _measuredTargetExit?.TrySetResult(new RuntimeContainerExit(1, false, "target exited"));
            if (SidecarExitsDuringExec)
                _measurementSidecarExit?.TrySetResult(new RuntimeContainerExit(1, false, "sidecar exited"));
            var exception = NextContainerExecStartException;
            NextContainerExecStartException = null;
            return exception is null
                ? Task.FromResult<Stream>(new MemoryStream(ContainerLogBytes, writable: false)) : Task.FromException<Stream>(exception);
        }

        public Task<RuntimeContainerExecInspection> InspectContainerExecAsync(string execId, CancellationToken cancellationToken = default)
        {
            Assert.Equal(RuntimeExecId, execId);
            RuntimeLifecycle.Add($"inspect-exec:{execId}");
            var exception = NextContainerExecInspectException;
            NextContainerExecInspectException = null;
            return exception is null
                ? Task.FromResult(ExecInspection) : Task.FromException<RuntimeContainerExecInspection>(exception);
        }

        public Task WaitForRuntimeMeasurementArmedAsync(string sidecarContainerId, string token, string targetContainerId, CancellationToken cancellationToken = default)
        {
            AssertMeasurementBinding(sidecarContainerId, token, targetContainerId);
            RuntimeLifecycle.Add($"armed:{sidecarContainerId}");
            var exception = NextRuntimeMeasurementArmedException;
            NextRuntimeMeasurementArmedException = null;
            return exception is null ? Task.CompletedTask : Task.FromException(exception);
        }

        public Task<RuntimeContainerMeasurement> WaitForRuntimeMeasurementAsync(string sidecarContainerId, string token, string targetContainerId, CancellationToken cancellationToken = default)
        {
            AssertMeasurementBinding(sidecarContainerId, token, targetContainerId);
            RuntimeLifecycle.Add($"completion:{sidecarContainerId}");
            if (SidecarExitsBeforeCompletion)
                _measurementSidecarExit?.TrySetResult(new RuntimeContainerExit(1, false, "sidecar exited"));
            var exception = NextRuntimeMeasurementException;
            NextRuntimeMeasurementException = null;
            return exception is null
                ? Task.FromResult(RuntimeMeasurement) : Task.FromException<RuntimeContainerMeasurement>(exception);
        }

        public Task UploadRuntimeMeasurementSignalAsync(string sidecarContainerId, string token, string targetContainerId, RuntimeMeasurementSignalKind signalKind, CancellationToken cancellationToken = default)
        {
            AssertMeasurementBinding(sidecarContainerId, token, targetContainerId);
            MeasurementSignals.Add((sidecarContainerId, token, targetContainerId, signalKind));
            RuntimeLifecycle.Add($"signal:{signalKind.ToString().ToLowerInvariant()}:{sidecarContainerId}");
            if (signalKind == RuntimeMeasurementSignalKind.Finish)
                _measurementSidecarExit?.TrySetResult(MeasurementSidecarExit);
            return Task.CompletedTask;
        }

        private void AssertMeasurementBinding(string sidecarContainerId, string token, string targetContainerId)
        {
            Assert.Equal(RuntimeMeasurementSidecarId, sidecarContainerId);
            Assert.Equal(RuntimeTargetContainerId, targetContainerId);
            Assert.Equal(_measurementToken, token);
        }

        public Task<Stream> AttachContainerOutputAsync(string containerId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.True(_attachedContainers.Add(containerId));
            RuntimeLifecycle.Add($"attach:{containerId}");
            return Task.FromResult<Stream>(new MemoryStream(ContainerLogBytes, writable: false));
        }

        public Task StartContainerAsync(string containerId, CancellationToken cancellationToken = default)
        {
            if (containerId.StartsWith("runtime-", StringComparison.Ordinal))
                Assert.True(_attachedContainers.Remove(containerId));
            RuntimeLifecycle.Add($"start-attempt:{containerId}");
            var exception = containerId == RuntimeMeasurementSidecarId
                ? NextSidecarStartException : NextStartContainerException;
            if (containerId == RuntimeMeasurementSidecarId)
                NextSidecarStartException = null;
            else
                NextStartContainerException = null;
            if (exception is not null)
                return Task.FromException(exception);
            StartedContainers.Add(containerId);
            RuntimeLifecycle.Add($"start:{containerId}");
            WorkspaceLifecycle.Add($"start:{containerId}");
            if (containerId == RuntimeMeasurementSidecarId && SidecarExitsBeforeArmed)
                _measurementSidecarExit?.TrySetResult(new RuntimeContainerExit(1, false, "sidecar exited"));
            return Task.CompletedTask;
        }

        public async Task<IRuntimeContainerResourceMonitor> StartContainerResourceMonitorAsync(string containerId, CancellationToken cancellationToken = default)
        {
            RuntimeLifecycle.Add($"monitor:{containerId}");
            var exception = NextResourceMonitorStartException;
            NextResourceMonitorStartException = null;
            if (exception is not null)
                throw exception;
            if (BlockResourceMonitorAttachUntilCancellation)
            {
                ResourceMonitorAttachEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The blocked stats attach completed without cancellation.");
            }
            ResourceMonitorStarts.Add(containerId);
            var firstSampleException = NextResourceMonitorFirstSampleException;
            NextResourceMonitorFirstSampleException = null;
            var stopException = NextResourceMonitorStopException;
            NextResourceMonitorStopException = null;
            return new SessionResourceMonitor(
                ResourceUsage,
                firstSampleException,
                stopException,
                BlockResourceMonitorFirstSampleUntilCancellation,
                SuppressPostCompletionSample,
                () =>
                {
                    RuntimeLifecycle.Add($"sample:{containerId}");
                    ResourceMonitorFirstSampleEntered.TrySetResult();
                },
                () => RuntimeLifecycle.Add($"post-sample:{containerId}"),
                () =>
                {
                    ResourceMonitorStops.Add($"monitor:{containerId}");
                    RuntimeLifecycle.Add($"monitor-stop:{containerId}");
                },
                () =>
                {
                    ResourceMonitorDisposals.Add($"monitor:{containerId}");
                    RuntimeLifecycle.Add($"monitor-dispose:{containerId}");
                });
        }

        public Task StopContainerAsync(string containerId, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Assert.InRange(timeout, TimeSpan.FromMilliseconds(1), TimeSpan.FromSeconds(10));
            var exception = NextStopContainerException;
            NextStopContainerException = null;
            if (exception is not null)
                return Task.FromException(exception);
            StoppedContainers.Add(containerId);
            WorkspaceLifecycle.Add($"stop:{containerId}");
            RuntimeLifecycle.Add($"stop:{containerId}");
            if (containerId == RuntimeTargetContainerId)
                _measuredTargetExit?.TrySetResult(MeasuredKeeperStopExit);
            return Task.CompletedTask;
        }

        public Task<RuntimeContainerExit> WaitContainerAsync(string containerId, CancellationToken cancellationToken = default)
        {
            if (containerId == RuntimeTargetContainerId && _measuredTargetExit is not null)
            {
                RuntimeLifecycle.Add($"wait-target:{containerId}");
                var measuredException = NextWaitContainerException;
                NextWaitContainerException = null;
                if (measuredException is not null)
                    return Task.FromException<RuntimeContainerExit>(measuredException);
                if (TargetExitsBeforeBaseline)
                    _measuredTargetExit.TrySetResult(new RuntimeContainerExit(1, false, "target exited"));
                return _measuredTargetExit.Task.WaitAsync(cancellationToken);
            }
            if (containerId == RuntimeMeasurementSidecarId && _measurementSidecarExit is not null)
            {
                RuntimeLifecycle.Add($"wait-sidecar:{containerId}");
                return _measurementSidecarExit.Task.WaitAsync(cancellationToken);
            }
            var exception = NextWaitContainerException;
            NextWaitContainerException = null;
            if (exception is not null)
                return Task.FromException<RuntimeContainerExit>(exception);
            var exit = NextWaitContainerExit ?? new RuntimeContainerExit(0, false, null);
            NextWaitContainerExit = null;
            return Task.FromResult(exit);
        }

        public Task KillContainerAsync(string containerId, CancellationToken cancellationToken = default)
        {
            var exception = NextKillContainerException;
            NextKillContainerException = null;
            if (exception is not null)
                return Task.FromException(exception);
            KilledContainers.Add(containerId);
            WorkspaceLifecycle.Add($"kill:{containerId}");
            return Task.CompletedTask;
        }

        public Task RemoveContainerAsync(string containerId, CancellationToken cancellationToken = default)
        {
            RemoveContainerAttempts.Add(containerId);
            if (FailRuntimeContainerRemoval && (containerId.StartsWith("runtime-", StringComparison.Ordinal) || StringComparer.Ordinal.Equals(containerId, RuntimeTargetContainerId) || StringComparer.Ordinal.Equals(containerId, RuntimeMeasurementSidecarId)))
            {
                CleanupLifecycle.Add($"remove-failed:{containerId}");
                return Task.FromException(new HttpRequestException("Runtime container removal failed."));
            }
            var exception = NextRemoveContainerException;
            NextRemoveContainerException = null;
            if (exception is not null)
            {
                CleanupLifecycle.Add($"remove-failed:{containerId}");
                return Task.FromException(exception);
            }
            RemovedContainers.Add(containerId);
            CleanupLifecycle.Add($"remove:{containerId}");
            RuntimeLifecycle.Add($"remove:{containerId}");
            return Task.CompletedTask;
        }

        public Task RemoveWorkspaceVolumeAsync(string volumeName, CancellationToken cancellationToken = default)
        {
            RemovedVolumes.Add(volumeName);
            CleanupLifecycle.Add($"volume:{volumeName}");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ManagedRuntimeContainer>> ListManagedContainersAsync(string managementLabel, string resourceScope, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ManagedRuntimeContainer>>([]);

        public Task<IReadOnlyList<ManagedWorkspaceVolume>> ListManagedWorkspaceVolumesAsync(string managementLabel, string resourceScope, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ManagedWorkspaceVolume>>([]);

        private async Task RecordArchiveAsync(Stream archive, CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(archive, Encoding.UTF8, leaveOpen: true);
            var content = await reader.ReadToEndAsync(cancellationToken);
            UploadedArchives.Add(content);
            WorkspaceLifecycle.Add($"upload:{content}");
        }

        private sealed class SessionResourceMonitor(RuntimeContainerResourceUsage usage, Exception? firstSampleException, Exception? stopException, bool blockFirstSampleUntilCancellation, bool suppressPostCompletionSample, Action onFirstSample, Action onPostSample, Action onStop, Action onDispose) : IRuntimeContainerResourceMonitor
        {
            private int _sampleWaited;
            private int _sampleCount;
            private int _stopped;
            private int _disposed;

            public int SampleCount => Volatile.Read(ref _sampleCount);

            public async Task WaitForSampleAfterAsync(int checkpoint, CancellationToken cancellationToken = default)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(checkpoint);
                if (checkpoint == 0 && Interlocked.Exchange(ref _sampleWaited, 1) == 0)
                {
                    onFirstSample();
                    if (blockFirstSampleUntilCancellation)
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                        throw new InvalidOperationException("The blocked first stats sample completed without cancellation.");
                    }
                    if (firstSampleException is not null)
                        throw firstSampleException;
                }
                else
                {
                    onPostSample();
                    if (suppressPostCompletionSample)
                        return;
                }

                Volatile.Write(ref _sampleCount, checked(checkpoint + 1));
            }

            public async Task WaitForFirstSampleAsync(CancellationToken cancellationToken = default)
            {
                await WaitForSampleAfterAsync(0, cancellationToken);
            }

            public Task<RuntimeContainerResourceUsage> StopAsync(CancellationToken cancellationToken = default)
            {
                if (Interlocked.Exchange(ref _stopped, 1) == 0)
                    onStop();
                return stopException is null
                    ? Task.FromResult(usage with { SampleCount = Math.Max(usage.SampleCount, SampleCount) })
                    : Task.FromException<RuntimeContainerResourceUsage>(stopException);
            }

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    onDispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
