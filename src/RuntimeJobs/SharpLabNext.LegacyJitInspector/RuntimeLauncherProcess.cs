using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using SharpLabNext.RuntimeJobs;

namespace SharpLabNext.LegacyJitInspector
{
    /// <summary>Runs a launcher artifact (for example a DotCL FASL) through its language runtime under this Wine .NET host.</summary>
    internal static class RuntimeLauncherProcess
    {
        public static int Run(RuntimeLaunchSpec launch, string assemblyPath, string[] userArguments)
        {
            ProcessStartInfo startInfo = CreateStartInfo(launch, assemblyPath, userArguments, ResolveCurrentHostPath());
            using (Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("The runtime launcher '" + launch.Id + "' could not be started."))
            {
                Task input = ForwardInputAsync(process.StandardInput.BaseStream);
                process.WaitForExit();
                input.GetAwaiter().GetResult();
                return process.ExitCode;
            }
        }

        internal static ProcessStartInfo CreateStartInfo(RuntimeLaunchSpec launch, string assemblyPath, string[] userArguments, string hostPath)
        {
            string artifactRoot = Path.GetDirectoryName(Path.GetFullPath(assemblyPath)) ?? throw new InvalidOperationException("The entry assembly has no parent directory.");
            ResolvedRuntimeLaunch resolved = launch.Resolve(artifactRoot, userArguments);
            if (string.IsNullOrWhiteSpace(hostPath))
                throw new InvalidOperationException("The .NET host path is unavailable.");

            return new ProcessStartInfo(hostPath, RuntimeLaunchSpec.CreateCommandLine(resolved.Arguments))
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true,
                WorkingDirectory = resolved.WorkingDirectory
            };
        }

        private static string ResolveCurrentHostPath()
        {
            using (Process process = Process.GetCurrentProcess())
            {
                ProcessModule module = process.MainModule;
                if (module == null || string.IsNullOrWhiteSpace(module.FileName))
                    throw new InvalidOperationException("The .NET host path is unavailable.");
                return module.FileName;
            }
        }

        private static async Task ForwardInputAsync(Stream destination)
        {
            try
            {
                string inputPath = Environment.GetEnvironmentVariable("SHARPLABNEXT_STDIN_PATH");
                if (!string.IsNullOrWhiteSpace(inputPath) && File.Exists(inputPath))
                {
                    using (var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, true))
                        await input.CopyToAsync(destination).ConfigureAwait(false);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                destination.Dispose();
            }
        }
    }
}
