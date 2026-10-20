using System.Diagnostics;
using System.Text;
using SharpLabNext.RuntimeProtocol;

namespace SharpLabNext.IntegrationTests;

public sealed class LegacyRunOutputTests
{
    [Fact]
    public async Task RuntimeLauncherFramesTheProfileWineEntryOutputAndExit()
    {
        var root = FindRepositoryRoot();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? throw new InvalidOperationException("The test build configuration could not be resolved.");
        var helper = Path.Combine(root, "src", "RuntimeJobs", "SharpLabNext.LegacyJitInspector", "bin", configuration, "netcoreapp2.0", "SharpLabNext.LegacyJitInspector.dll");
        var fixtureDirectory = Path.Combine(root, "tests", "Fixtures", "SharpLabNext.RuntimeCapabilityProbe", "bin", configuration, "netcoreapp2.0");
        var artifactDirectory = Path.Combine(Path.GetTempPath(), "sharplabnext-runtime-launcher-wine-" + Guid.NewGuid().ToString("N"));
        var windowsDirectory = Path.Combine(artifactDirectory, "win");
        Directory.CreateDirectory(windowsDirectory);
        try
        {
            var rootRuntime = Path.Combine(artifactDirectory, "runtime.dll");
            var windowsRuntime = Path.Combine(windowsDirectory, "runtime.dll");
            await File.WriteAllBytesAsync(rootRuntime, [], TestContext.Current.CancellationToken);
            File.Copy(Path.Combine(fixtureDirectory, "SharpLabNext.RuntimeCapabilityProbe.dll"), windowsRuntime);
            File.Copy(Path.Combine(fixtureDirectory, "SharpLabNext.RuntimeCapabilityProbe.dll"), Path.Combine(windowsDirectory, "SharpLabNext.RuntimeCapabilityProbe.dll"));
            File.Copy(Path.Combine(fixtureDirectory, "SharpLabNext.RuntimeCapabilityProbe.deps.json"), Path.Combine(windowsDirectory, "runtime.deps.json"));
            File.Copy(Path.Combine(fixtureDirectory, "SharpLabNext.RuntimeCapabilityProbe.runtimeconfig.json"), Path.Combine(windowsDirectory, "runtime.runtimeconfig.json"));
            await File.WriteAllBytesAsync(Path.Combine(windowsDirectory, "runtime.core"), [], TestContext.Current.CancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(artifactDirectory, "program.image"), [], TestContext.Current.CancellationToken);

            var startInfo = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            startInfo.ArgumentList.Add(helper);
            startInfo.ArgumentList.Add("run");
            startInfo.ArgumentList.Add(rootRuntime);
            startInfo.ArgumentList.Add("--");
            startInfo.ArgumentList.Add("stream");
            // The probe sees the launcher's first fixed argument as its mode, which it rejects with exit code 2.
            startInfo.Environment["SHARPLABNEXT_RUNTIME_LAUNCHER"] = "test-launcher-v1";
            startInfo.Environment["SHARPLABNEXT_RUNTIME_LAUNCH_ENTRY"] = "win/runtime.dll";
            startInfo.Environment["SHARPLABNEXT_RUNTIME_LAUNCH_WORKDIR"] = "win";
            startInfo.Environment["SHARPLABNEXT_RUNTIME_LAUNCH_ARGC"] = "4";
            startInfo.Environment["SHARPLABNEXT_RUNTIME_LAUNCH_ARG_0"] = "--no-init";
            startInfo.Environment["SHARPLABNEXT_RUNTIME_LAUNCH_ARG_1"] = "--core";
            startInfo.Environment["SHARPLABNEXT_RUNTIME_LAUNCH_ARG_2"] = "{file:win/runtime.core}";
            startInfo.Environment["SHARPLABNEXT_RUNTIME_LAUNCH_ARG_3"] = "{file:program.image}";
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The legacy runtime launcher process could not be started.");
            var stderrTask = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            var reader = new RuntimeFrameLogReader(process.StandardOutput.BaseStream);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var frames = new List<RuntimeFrame>();
            while (await reader.ReadAsync(cancellationToken: timeout.Token) is { } frame)
                frames.Add(frame);
            await process.WaitForExitAsync(timeout.Token);

            Assert.Equal(2, process.ExitCode);
            Assert.Empty(await stderrTask);
            var stderr = Assert.Single(frames, static frame => frame.Kind == RuntimeFrameKind.Stderr);
            Assert.Equal("unknown capability probe mode", Encoding.UTF8.GetString(stderr.Payload.Span));
            Assert.DoesNotContain(frames, static frame => frame.Kind == RuntimeFrameKind.Stdout);
            var exit = Assert.Single(frames, static frame => frame.Kind == RuntimeFrameKind.Exit);
            using var exitJson = System.Text.Json.JsonDocument.Parse(exit.Payload);
            Assert.Equal("non-zero-exit", exitJson.RootElement.GetProperty("Status").GetString());
            Assert.Equal(2, exitJson.RootElement.GetProperty("ExitCode").GetInt32());
        }
        finally
        {
            Directory.Delete(artifactDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ManagedAndNativeWritesShareOneCapturePosition()
    {
        using var process = StartLegacyRun("interleaved-output", maximumOutputBytes: 1024 * 1024);
        var stderrTask = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var reader = new RuntimeFrameLogReader(process.StandardOutput.BaseStream);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        while (await reader.ReadAsync(cancellationToken: timeout.Token) is { } frame)
        {
            if (frame.Kind == RuntimeFrameKind.Stdout)
                stdout.Write(frame.Payload.Span);
            else if (frame.Kind == RuntimeFrameKind.Stderr)
                stderr.Write(frame.Payload.Span);
        }
        await process.WaitForExitAsync(timeout.Token);

        Assert.Equal(0, process.ExitCode);
        Assert.Empty(await stderrTask);
        Assert.Equal("stdout-managed-a|stdout-native-b|stdout-managed-c", Encoding.UTF8.GetString(stdout.ToArray()));
        Assert.Equal("stderr-managed-a|stderr-native-b|stderr-managed-c", Encoding.UTF8.GetString(stderr.ToArray()));
    }

    [Fact]
    public async Task OutputIsFramedBeforeTheLegacyEntryPointReturns()
    {
        using var process = StartLegacyRun("stream", maximumOutputBytes: 1024 * 1024);
        var stderrTask = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var reader = new RuntimeFrameLogReader(process.StandardOutput.BaseStream);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        var first = await reader.ReadAsync(cancellationToken: timeout.Token);

        Assert.NotNull(first);
        Assert.Equal(RuntimeFrameKind.Stdout, first!.Kind);
        Assert.Equal("stream-first", Encoding.UTF8.GetString(first.Payload.Span));
        Assert.False(process.HasExited);

        var remaining = new List<RuntimeFrame>();
        while (await reader.ReadAsync(cancellationToken: timeout.Token) is { } frame)
            remaining.Add(frame);
        await process.WaitForExitAsync(timeout.Token);

        Assert.Equal(0, process.ExitCode);
        Assert.Empty(await stderrTask);
        Assert.Contains(remaining, static frame => frame.Kind == RuntimeFrameKind.Stderr && Encoding.UTF8.GetString(frame.Payload.Span) == "stream-second");
        Assert.Contains(remaining, static frame => frame.Kind == RuntimeFrameKind.Exit);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(64 * 1024)]
    public async Task OutputOverflowIsFramedWhileTheLegacyEntryPointIsStillRunning(int maximumOutputBytes)
    {
        using var process = StartLegacyRun("output-limit", maximumOutputBytes);
        var stderrTask = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var reader = new RuntimeFrameLogReader(process.StandardOutput.BaseStream);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        long observed = 0;
        try
        {
            while (observed <= maximumOutputBytes)
            {
                var frame = await reader.ReadAsync(cancellationToken: timeout.Token);
                Assert.NotNull(frame);
                if (frame!.Kind is RuntimeFrameKind.Stdout or RuntimeFrameKind.Stderr)
                    observed += frame.Payload.Length;
            }

            Assert.Equal(maximumOutputBytes + 1, observed);
            Assert.False(process.HasExited);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
        }

        _ = await stderrTask;
    }

    private static Process StartLegacyRun(string mode, int maximumOutputBytes)
    {
        var root = FindRepositoryRoot();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name ?? throw new InvalidOperationException("The test build configuration could not be resolved.");
        var helper = Path.Combine(root, "src", "RuntimeJobs", "SharpLabNext.LegacyJitInspector", "bin", configuration, "netcoreapp2.0", "SharpLabNext.LegacyJitInspector.dll");
        var fixture = Path.Combine(root, "tests", "Fixtures", "SharpLabNext.LegacyJitFixture", "bin", configuration, "netcoreapp2.0", "SharpLabNext.LegacyJitFixture.dll");
        Assert.True(File.Exists(helper), $"Legacy helper is missing: {helper}");
        Assert.True(File.Exists(fixture), $"Legacy fixture is missing: {fixture}");

        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add(helper);
        startInfo.ArgumentList.Add("run");
        startInfo.ArgumentList.Add(fixture);
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(mode);
        startInfo.Environment["SHARPLABNEXT_MAX_OUTPUT_BYTES"] =
            maximumOutputBytes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Process.Start(startInfo) ?? throw new InvalidOperationException("The legacy run fixture process could not be started.");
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
        throw new DirectoryNotFoundException("SharpLabNext.slnx was not found above the test output directory.");
    }
}
