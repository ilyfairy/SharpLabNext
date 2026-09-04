using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace SharpLabNext.LegacyJitInspector
{
    internal static class DotClRuntimeLauncher
    {
        public const string Id = "dotcl-v1";
        private const string RuntimeAssembly = "runtime.dll";
        private const string WindowsAssetsDirectory = "dotcl";
        private const string WindowsRidDirectory = "win-x64";
        private const string RuntimeDependencies = "runtime.deps.json";
        private const string RuntimeConfiguration = "runtime.runtimeconfig.json";
        private const string RuntimeSupportAssembly = "DotCL.Runtime.dll";
        private const string CoreFile = "dotcl.core";
        private const string UserFaslFile = "dotcl.user.fasl";
        private static readonly char[] CommandLineSeparators = { ' ', '\t', '\n', '\v', '"' };

        public static int Run(string assemblyPath, string[] userArguments)
        {
            ProcessStartInfo startInfo = CreateStartInfo(assemblyPath, userArguments, ResolveCurrentHostPath());
            using (Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("The DotCL runtime could not be started."))
            {
                Task input = ForwardInputAsync(process.StandardInput.BaseStream);
                process.WaitForExit();
                input.GetAwaiter().GetResult();
                return process.ExitCode;
            }
        }

        internal static ProcessStartInfo CreateStartInfo(string assemblyPath, string[] userArguments, string hostPath)
        {
            string fullAssemblyPath = Path.GetFullPath(assemblyPath);
            if (!string.Equals(Path.GetFileName(fullAssemblyPath), RuntimeAssembly, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The DotCL launcher requires '" + RuntimeAssembly + "' as the entry assembly.");
            string artifactDirectory = Path.GetDirectoryName(fullAssemblyPath) ?? throw new InvalidOperationException("The DotCL entry assembly has no parent directory.");
            string windowsDirectory = Path.Combine(artifactDirectory, WindowsAssetsDirectory, WindowsRidDirectory);
            string windowsRuntimePath = Path.Combine(windowsDirectory, RuntimeAssembly);
            string corePath = Path.Combine(windowsDirectory, CoreFile);
            string faslPath = Path.Combine(artifactDirectory, UserFaslFile);
            EnsureFileExists(windowsRuntimePath);
            EnsureFileExists(Path.Combine(windowsDirectory, RuntimeDependencies));
            EnsureFileExists(Path.Combine(windowsDirectory, RuntimeConfiguration));
            EnsureFileExists(Path.Combine(windowsDirectory, RuntimeSupportAssembly));
            EnsureFileExists(corePath);
            EnsureFileExists(faslPath);
            if (string.IsNullOrWhiteSpace(hostPath))
                throw new InvalidOperationException("The .NET host path is unavailable.");

            return new ProcessStartInfo(hostPath, CreateCommandLine(CreateArguments(windowsRuntimePath, corePath, faslPath, userArguments)))
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true,
                WorkingDirectory = windowsDirectory
            };
        }

        internal static string[] CreateArguments(string assemblyPath, string corePath, string faslPath, string[] userArguments)
        {
            var arguments = new string[5 + (userArguments == null ? 0 : userArguments.Length)];
            arguments[0] = assemblyPath;
            arguments[1] = "--no-init";
            arguments[2] = "--core";
            arguments[3] = corePath;
            arguments[4] = faslPath;
            if (userArguments != null && userArguments.Length > 0)
                Array.Copy(userArguments, 0, arguments, 5, userArguments.Length);
            return arguments;
        }

        internal static string CreateCommandLine(IReadOnlyList<string> arguments)
        {
            var commandLine = new StringBuilder();
            for (int index = 0; index < arguments.Count; index++)
            {
                if (index > 0)
                    commandLine.Append(' ');
                AppendQuotedArgument(commandLine, arguments[index]);
            }
            return commandLine.ToString();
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

        private static void EnsureFileExists(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("The DotCL Windows runtime assets are incomplete.", path);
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

        private static void AppendQuotedArgument(StringBuilder commandLine, string argument)
        {
            if (argument == null)
                throw new ArgumentNullException(nameof(argument));
            if (argument.Length > 0 && argument.IndexOfAny(CommandLineSeparators) < 0)
            {
                commandLine.Append(argument);
                return;
            }

            commandLine.Append('"');
            int backslashes = 0;
            foreach (char character in argument)
            {
                if (character == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (character == '"')
                {
                    commandLine.Append('\\', backslashes * 2 + 1);
                    commandLine.Append('"');
                    backslashes = 0;
                    continue;
                }
                commandLine.Append('\\', backslashes);
                backslashes = 0;
                commandLine.Append(character);
            }
            commandLine.Append('\\', backslashes * 2);
            commandLine.Append('"');
        }
    }
}
