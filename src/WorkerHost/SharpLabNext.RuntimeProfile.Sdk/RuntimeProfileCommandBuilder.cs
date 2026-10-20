namespace SharpLabNext.RuntimeProfile.Sdk;

public static class RuntimeProfileCommandBuilder
{
    private const int MaximumDynamicArgumentLength = 32 * 1024;

    public static IReadOnlyList<string> CreateRunCommand(RuntimeProfileDefinition profile, string normalizedEntryAssembly, IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(arguments);
        var operation = profile.Operations?.Run ?? throw new NotSupportedException($"Runtime profile '{profile.Id}' does not declare a Run operation.");
        return CreateOperationCommand(operation, RuntimeProfileValidation.Validate(operation), normalizedEntryAssembly, arguments, methodFilter: null);
    }

    public static IReadOnlyList<string> CreateJitCommand(RuntimeProfileDefinition profile, string normalizedEntryAssembly, string? methodFilter)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var operation = profile.Operations?.Jit ?? throw new NotSupportedException($"Runtime profile '{profile.Id}' does not declare a JIT operation.");
        return CreateOperationCommand(operation, RuntimeProfileValidation.Validate(operation), normalizedEntryAssembly, arguments: [], methodFilter);
    }

    private static List<string> CreateOperationCommand(RuntimeOperationDefinition operation, IReadOnlyList<string> validationFailures, string normalizedEntryAssembly, IReadOnlyList<string> arguments, string? methodFilter)
    {
        if (validationFailures.Count > 0)
        {
            throw new InvalidOperationException($"The runtime operation command is invalid: {string.Join(" ", validationFailures)}");
        }

        var entryAssembly = WorkspaceFile(normalizedEntryAssembly, operation.PathStyle);
        ValidateDynamicValue(methodFilter, nameof(methodFilter));
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] is null)
                throw new ArgumentException("Runtime arguments cannot contain null values.", nameof(arguments));
            ValidateDynamicValue(arguments[index], $"arguments[{index}]");
        }

        var command = new List<string>(operation.Command.Argv.Count + arguments.Count + 1)
        {
            operation.Command.Executable
        };
        foreach (var token in operation.Command.Argv)
        {
            switch (token)
            {
                case RuntimeOperationPlaceholders.EntryAssembly:
                    command.Add(entryAssembly);
                    break;
                case RuntimeOperationPlaceholders.Arguments:
                    command.AddRange(arguments);
                    break;
                case RuntimeOperationPlaceholders.MethodFilter when !string.IsNullOrWhiteSpace(methodFilter):
                    command.Add(methodFilter);
                    break;
                case RuntimeOperationPlaceholders.MethodFilter:
                    break;
                default:
                    command.Add(token);
                    break;
            }
        }
        return command;
    }

    private static string WorkspaceFile(string normalizedArtifactPath, string pathStyle)
    {
        var unixPath = WorkspaceFile(normalizedArtifactPath);
        return pathStyle switch
        {
            RuntimeOperationPathStyles.Unix => unixPath,
            RuntimeOperationPathStyles.WineZ => $"Z:{unixPath.Replace('/', '\\')}",
            _ => throw new InvalidOperationException($"Runtime operation path style '{pathStyle}' is not supported.")
        };
    }

    private static void ValidateDynamicValue(string? value, string parameterName)
    {
        if (value is null)
            return;
        if (value.Length > MaximumDynamicArgumentLength || value.Contains('\0'))
        {
            throw new ArgumentException("Runtime arguments cannot exceed 32768 characters or contain NUL characters.", parameterName);
        }
    }

    public static string WorkspaceFile(string normalizedArtifactPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedArtifactPath);
        if (normalizedArtifactPath.Length > 4096 || normalizedArtifactPath.Contains('\0') || normalizedArtifactPath.StartsWith('/') || normalizedArtifactPath.Contains('\\') || normalizedArtifactPath.Split('/').Any(static segment => segment is "" or "." or ".."))
        {
            throw new ArgumentException("The artifact path must be normalized and relative.", nameof(normalizedArtifactPath));
        }
        return $"{RuntimeImageLayout.WorkspacePath}/{normalizedArtifactPath}";
    }
}
