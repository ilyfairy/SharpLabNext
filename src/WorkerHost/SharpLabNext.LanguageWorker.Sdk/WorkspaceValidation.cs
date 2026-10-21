using Microsoft.AspNetCore.Http;
using SharpLabNext.Contracts;

namespace SharpLabNext.LanguageWorker.Sdk;

/// <summary>What a compiler accepts from a workspace; anything else is rejected before the compiler starts.</summary>
public sealed record WorkspacePolicy(string DisplayName, IReadOnlyList<string> SourceExtensions, bool SingleFile, IReadOnlyList<BuildOutputKind> OutputKinds)
{
    public bool AllowsPortablePdb { get; init; } = true;

    public bool AllowsPreprocessorSymbols { get; init; }

    /// <summary>A language-specific check of each source file (for example forbidden preprocessor directives).</summary>
    public Action<ValidatedSourceFile>? ValidateSource { get; init; }

    /// <summary>
    /// Whether a requested language version (never null) is accepted for the compiler version. The default accepts
    /// <c>default</c>, <c>latest</c> and the exact compiler version.
    /// </summary>
    public Func<string, string, bool>? AcceptsLanguageVersion { get; init; }
}

public sealed record ValidatedSourceFile(string Path, long Version, string Text);

/// <summary>A workspace whose paths are normalized relative paths and whose files are in compilation (source) order.</summary>
public sealed record ValidatedWorkspace(WorkspaceSnapshot Snapshot, IReadOnlyList<ValidatedSourceFile> Files, BuildOptions Options)
{
    public ValidatedSourceFile SingleFile => Files.Count == 1 ? Files[0] : throw new InvalidOperationException("The workspace has more than one source file.");
}

public static class WorkspaceValidator
{
    private const int MaximumPathLength = 240;

    /// <summary>Validates what the endpoint does not: paths, extensions, file versions, source order and build options.</summary>
    public static ValidatedWorkspace Validate(BuildRequest request, WorkspacePolicy policy, string compilerVersion)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(policy);
        var name = policy.DisplayName;
        if (string.IsNullOrWhiteSpace(request.PipelineResolutionId))
            throw Invalid("invalid-request", "Pipeline resolution ID is required.");
        var workspace = request.Workspace;
        if (workspace.Revision < 0 || workspace.SelectionRevision < 0)
            throw Invalid("invalid-workspace", $"The {name} workspace metadata is invalid.");
        if (policy.SingleFile && workspace.Files.Count != 1)
            throw Invalid("invalid-workspace", $"A {name} workspace must contain exactly one source file.");

        var files = new Dictionary<string, ValidatedSourceFile>(StringComparer.Ordinal);
        foreach (var source in workspace.Files)
        {
            if (source.Version < 0)
                throw Invalid("invalid-workspace", $"{name} file versions cannot be negative.");
            var path = NormalizeRelativePath(source.Path, name);
            if (!policy.SourceExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)))
                throw Invalid("invalid-workspace", $"{name} source files must use the {string.Join(" or ", policy.SourceExtensions)} extension.");
            if (source.Text.Contains('\0'))
                throw Invalid("invalid-workspace", $"The {name} source contains a null character.");
            var file = new ValidatedSourceFile(path, source.Version, source.Text);
            if (!files.TryAdd(path, file))
                throw Invalid("invalid-workspace", $"{name} workspace paths must be unique.");
            policy.ValidateSource?.Invoke(file);
        }

        var order = workspace.SourceOrder.Select(path => NormalizeRelativePath(path, name)).ToArray();
        if (order.Length != files.Count || order.Distinct(StringComparer.Ordinal).Count() != order.Length || !order.All(files.ContainsKey) || !files.ContainsKey(NormalizeRelativePath(workspace.ActiveFile, name)))
            throw Invalid("invalid-workspace", $"SourceOrder and ActiveFile must identify the {name} source files.");

        ValidateOptions(request.EffectiveOptions, policy, compilerVersion);
        return new ValidatedWorkspace(workspace, order.Select(path => files[path]).ToArray(), request.EffectiveOptions);
    }

    public static string NormalizeRelativePath(string path, string displayName)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaximumPathLength || path.Any(char.IsControl))
            throw Invalid("invalid-workspace", $"A {displayName} workspace path is invalid.");
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized) || normalized.Contains(':'))
            throw Invalid("invalid-workspace", $"{displayName} workspace paths must be relative.");
        var segments = normalized.Split('/');
        if (segments.Any(static segment => segment.Length == 0 || segment is "." or ".."))
            throw Invalid("invalid-workspace", $"{displayName} workspace paths cannot contain traversal segments.");
        return string.Join('/', segments);
    }

    private static void ValidateOptions(BuildOptions options, WorkspacePolicy policy, string compilerVersion)
    {
        var name = policy.DisplayName;
        if (!policy.OutputKinds.Contains(options.OutputKind))
            throw Invalid("unsupported-option", $"{name} does not support the {options.OutputKind} output kind.");
        if (options.AllowUnsafe)
            throw Invalid("unsupported-option", $"The C# allowUnsafe option does not apply to {name}.");
        if (options.EmitPortablePdb && !policy.AllowsPortablePdb)
            throw Invalid("unsupported-option", $"Portable PDB output is not available from the {name} compiler.");
        if (options.NullableContext is not (NullableContextMode.ProjectDefault or NullableContextMode.Disable))
            throw Invalid("unsupported-option", $"C# nullable context options do not apply to {name}.");
        if (options.LanguageVersion is { } languageVersion && !(policy.AcceptsLanguageVersion ?? AcceptsCompilerVersion)(languageVersion, compilerVersion))
            throw Invalid("unsupported-option", $"{name} language version '{languageVersion}' is not supported.");
        if (options.PreprocessorSymbols is { Count: > 0 } && !policy.AllowsPreprocessorSymbols)
            throw Invalid("unsupported-option", $"{name} preprocessor symbols are not exposed.");
        if (options.CheckOverflow)
            throw Invalid("unsupported-option", $"The C# overflow option does not apply to {name}.");
    }

    private static bool AcceptsCompilerVersion(string languageVersion, string compilerVersion) =>
        languageVersion is "default" or "latest" || StringComparer.Ordinal.Equals(languageVersion, compilerVersion);

    private static LanguageWorkerRequestException Invalid(string code, string message) => new(code, message, StatusCodes.Status400BadRequest);
}
