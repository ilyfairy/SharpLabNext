#if !NETCOREAPP2_0
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SharpLabNext.RuntimeJobs
{
    /// <summary>
    /// The runtime launcher the Supervisor approved for this artifact (SHARPLABNEXT_RUNTIME_LAUNCH_* from the runtime profile):
    /// the runtime host runs the entry with fixed arguments, where <c>{file:path}</c> names a file of the artifact, then the
    /// user's arguments. Shared by the Linux Runner and the Wine LegacyJitInspector, so it stays C# 7.3 (netcoreapp2.0).
    /// </summary>
    internal sealed class RuntimeLaunchSpec
    {
        private const string Prefix = "SHARPLABNEXT_RUNTIME_LAUNCH";
        private const string FileArgumentPrefix = "{file:";
        private const int MaximumArguments = 64;
        private static readonly char[] CommandLineSeparators = { ' ', '\t', '\n', '\v', '"' };

        internal RuntimeLaunchSpec(string id, string entry, string workingDirectory, string[] arguments)
        {
            Id = id;
            Entry = entry;
            WorkingDirectory = workingDirectory;
            Arguments = arguments;
        }

        public string Id { get; }

        public string Entry { get; }

        public string WorkingDirectory { get; }

        public IReadOnlyList<string> Arguments { get; }

        /// <summary>The approved launcher, or null when the artifact starts through its own entry point.</summary>
        public static RuntimeLaunchSpec FromEnvironment()
        {
            string id = Environment.GetEnvironmentVariable("SHARPLABNEXT_RUNTIME_LAUNCHER");
            if (string.IsNullOrWhiteSpace(id))
                return null;
            string entry = Required(Prefix + "_ENTRY");
            int count;
            if (!int.TryParse(Required(Prefix + "_ARGC"), NumberStyles.None, CultureInfo.InvariantCulture, out count) || count > MaximumArguments)
                throw new InvalidOperationException("The runtime launcher argument count is invalid.");
            var arguments = new string[count];
            for (int index = 0; index < count; index++)
                arguments[index] = Environment.GetEnvironmentVariable(Prefix + "_ARG_" + index.ToString(CultureInfo.InvariantCulture)) ?? throw new InvalidOperationException("A runtime launcher argument is missing.");
            string workingDirectory = Environment.GetEnvironmentVariable(Prefix + "_WORKDIR");
            return new RuntimeLaunchSpec(id, entry, string.IsNullOrEmpty(workingDirectory) ? null : workingDirectory, arguments);
        }

        /// <summary>The working directory and the full argument list (entry first), with every artifact path checked to exist inside the artifact.</summary>
        public ResolvedRuntimeLaunch Resolve(string artifactRoot, IReadOnlyList<string> userArguments)
        {
            string root = Path.GetFullPath(artifactRoot);
            var arguments = new List<string> { ResolveFile(root, Entry) };
            foreach (string argument in Arguments)
            {
                arguments.Add(argument.StartsWith(FileArgumentPrefix, StringComparison.Ordinal) && argument.EndsWith('}')
                    ? ResolveFile(root, argument.Substring(FileArgumentPrefix.Length, argument.Length - FileArgumentPrefix.Length - 1))
                    : argument);
            }
            if (userArguments != null)
                arguments.AddRange(userArguments);
            string workingDirectory = WorkingDirectory == null ? root : ResolvePath(root, WorkingDirectory);
            if (!Directory.Exists(workingDirectory))
                throw new DirectoryNotFoundException("The runtime launcher working directory is missing from the artifact.");
            return new ResolvedRuntimeLaunch(workingDirectory, arguments);
        }

        /// <summary>Quotes arguments for a Windows command line (CommandLineToArgvW rules); netcoreapp2.0 has no ProcessStartInfo.ArgumentList.</summary>
        public static string CreateCommandLine(IReadOnlyList<string> arguments)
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

        private static string Required(string name)
        {
            string value = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException("The runtime launcher setting '" + name + "' is missing.");
            return value;
        }

        private static string ResolveFile(string root, string relativePath)
        {
            string path = ResolvePath(root, relativePath);
            if (!File.Exists(path))
                throw new FileNotFoundException("The runtime launcher file is missing from the artifact.", path);
            return path;
        }

        private static string ResolvePath(string root, string relativePath)
        {
            if (Path.IsPathRooted(relativePath))
                throw new InvalidOperationException("Runtime launcher paths must be relative to the artifact.");
            string path = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            StringComparison comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!path.StartsWith(rootPrefix, comparison))
                throw new InvalidOperationException("Runtime launcher paths must stay inside the artifact.");
            return path;
        }

        private static void AppendQuotedArgument(StringBuilder commandLine, string argument)
        {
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

    internal sealed class ResolvedRuntimeLaunch
    {
        public ResolvedRuntimeLaunch(string workingDirectory, IReadOnlyList<string> arguments)
        {
            WorkingDirectory = workingDirectory;
            Arguments = arguments;
        }

        public string WorkingDirectory { get; }

        /// <summary>The entry's full path, the launcher arguments, then the user's arguments.</summary>
        public IReadOnlyList<string> Arguments { get; }
    }
}
