using System.Text;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.Lisp;

internal sealed record ValidatedLispWorkspace(WorkspaceSnapshot Snapshot, IReadOnlyList<ValidatedLispWorkspaceFile> OrderedFiles, string ActiveFile, BuildOptions Options);

internal sealed record ValidatedLispWorkspaceFile(string Path, long Version, string Text);

internal static class LispWorkspaceValidator
{
    public static ValidatedLispWorkspace Validate(BuildRequest request, LanguageWorkerCapabilityManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrWhiteSpace(request.PipelineResolutionId))
            throw new LispBuildRequestValidationException("Pipeline resolution ID is required.");
        if (!string.Equals(request.ToolchainId, LispToolchain.ToolchainId, StringComparison.Ordinal))
            throw new LispBuildRequestValidationException("This worker only accepts the 'dotcl-stable' toolchain.");
        if (request.Target is not (BuildTarget.Artifact or BuildTarget.CompileCheck))
            throw new LispBuildRequestValidationException($"Build target '{request.Target}' is not supported.");

        var workspace = request.Workspace ?? throw new LispBuildRequestValidationException("Workspace is required.");
        if (workspace.SchemaVersion != ContractSchemaVersions.WorkspaceSnapshot)
            throw new LispBuildRequestValidationException("The workspace schema version is not supported.");
        if (!string.Equals(workspace.LanguageId, LispToolchain.LanguageId, StringComparison.Ordinal))
            throw new LispBuildRequestValidationException("The Lisp worker only accepts Lisp workspaces.");
        if (workspace.Revision < 0 || workspace.SelectionRevision < 0)
            throw new LispBuildRequestValidationException("Workspace revisions cannot be negative.");
        if (!string.Equals(request.ReferenceSetId, workspace.ReferenceSetId, StringComparison.Ordinal))
            throw new LispBuildRequestValidationException("Request and workspace reference set IDs must match.");
        if (workspace.Files.Count == 0 || workspace.Files.Count > manifest.Limits.MaximumFiles)
            throw new LispBuildRequestValidationException($"Workspace must contain between 1 and {manifest.Limits.MaximumFiles} files.");

        var files = new Dictionary<string, ValidatedLispWorkspaceFile>(StringComparer.Ordinal);
        long totalBytes = 0;
        foreach (var file in workspace.Files)
        {
            if (file.Version < 0 || file.Version > int.MaxValue)
                throw new LispBuildRequestValidationException("Workspace file versions must fit a non-negative 32-bit integer.");
            if (file.Text is null)
                throw new LispBuildRequestValidationException("Workspace file text is required.");
            var path = NormalizeRelativePath(file.Path);
            if (!path.EndsWith(".lisp", StringComparison.OrdinalIgnoreCase) && !path.EndsWith(".cl", StringComparison.OrdinalIgnoreCase))
                throw new LispBuildRequestValidationException($"Workspace file '{path}' must use the .lisp or .cl extension.");
            if (!files.TryAdd(path, new ValidatedLispWorkspaceFile(path, file.Version, file.Text)))
                throw new LispBuildRequestValidationException($"Workspace contains duplicate path '{path}'.");
            totalBytes = checked(totalBytes + Encoding.UTF8.GetByteCount(file.Text));
            if (totalBytes > manifest.Limits.MaximumSourceUtf8Bytes)
                throw new LispBuildRequestValidationException("Workspace exceeds the total source size limit.");
            LispSourcePolicy.Validate(file.Text);
        }

        if (workspace.SourceOrder.Count != files.Count)
            throw new LispBuildRequestValidationException("SourceOrder must contain every Lisp file exactly once.");
        var ordered = new List<ValidatedLispWorkspaceFile>(files.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in workspace.SourceOrder)
        {
            var path = NormalizeRelativePath(item);
            if (!seen.Add(path) || !files.TryGetValue(path, out var file))
                throw new LispBuildRequestValidationException("SourceOrder contains duplicate or unknown files.");
            ordered.Add(file);
        }

        var activeFile = NormalizeRelativePath(workspace.ActiveFile);
        if (!files.ContainsKey(activeFile))
            throw new LispBuildRequestValidationException("ActiveFile must identify a workspace file.");
        ValidateOptions(request.EffectiveOptions);
        return new ValidatedLispWorkspace(workspace, ordered, activeFile, request.EffectiveOptions);
    }

    internal static string NormalizeRelativePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 240 || path.Any(char.IsControl))
            throw new LispBuildRequestValidationException("Workspace path is invalid.");
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized) || normalized.Contains(':'))
            throw new LispBuildRequestValidationException("Workspace paths must be relative.");
        var segments = normalized.Split('/');
        if (segments.Any(static segment => segment.Length == 0 || segment is "." or ".."))
            throw new LispBuildRequestValidationException("Workspace paths cannot contain traversal segments.");
        return string.Join('/', segments);
    }

    private static void ValidateOptions(BuildOptions options)
    {
        if (options.OutputKind != BuildOutputKind.Console)
            throw new LispBuildRequestValidationException("Lisp currently supports console output only.");
        if (options.AllowUnsafe)
            throw new LispBuildRequestValidationException("Lisp does not expose the allowUnsafe option.");
        if (options.NullableContext is not (NullableContextMode.ProjectDefault or NullableContextMode.Disable))
            throw new LispBuildRequestValidationException("Nullable context options are not applicable to Lisp.");
        if (options.LanguageVersion is not null && options.LanguageVersion is not ("default" or "latest"))
            throw new LispBuildRequestValidationException($"Lisp language version '{options.LanguageVersion}' is not supported by DotCL.");
        if (options.PreprocessorSymbols is { Count: > 0 })
            throw new LispBuildRequestValidationException("Lisp does not expose preprocessor symbols.");
        if (options.CheckOverflow)
            throw new LispBuildRequestValidationException("Lisp does not expose checked arithmetic options.");
    }
}

internal static class LispSourcePolicy
{
    private static readonly string[] ForbiddenTokens = ["nuget:require", "nuget:resolve", "ql:quickload", "quicklisp"];

    public static void Validate(string source)
    {
        foreach (var token in ReadTokens(source))
        {
            var lower = token.ToLowerInvariant();
            if (ForbiddenTokens.Any(lower.Contains))
                throw new LispBuildRequestValidationException($"Lisp form '{token}' is unavailable because execution is offline.");
        }
    }

    private static IEnumerable<string> ReadTokens(string source)
    {
        var token = new StringBuilder();
        var inString = false;
        var escaped = false;
        var blockCommentDepth = 0;
        for (var index = 0; index < source.Length; index++)
        {
            var character = source[index];
            if (blockCommentDepth > 0)
            {
                if (character == '#' && index + 1 < source.Length && source[index + 1] == '|')
                {
                    blockCommentDepth++;
                    index++;
                }
                else if (character == '|' && index + 1 < source.Length && source[index + 1] == '#')
                {
                    blockCommentDepth--;
                    index++;
                }
                continue;
            }
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (character == '\\')
                    escaped = true;
                else if (character == '"')
                    inString = false;
                continue;
            }
            if (character == '#' && index + 1 < source.Length && source[index + 1] == '\\')
            {
                foreach (var value in Flush(token))
                    yield return value;
                index += 2;
                if (index < source.Length && (char.IsLetterOrDigit(source[index]) || source[index] is '-' or '_'))
                    while (index + 1 < source.Length && !char.IsWhiteSpace(source[index + 1]) && source[index + 1] is not ('(' or ')' or ';' or '"'))
                        index++;
                continue;
            }
            if (character == ';')
            {
                foreach (var value in Flush(token))
                    yield return value;
                while (index + 1 < source.Length && source[index + 1] is not ('\r' or '\n'))
                    index++;
                continue;
            }
            if (character == '#' && index + 1 < source.Length && source[index + 1] == '|')
            {
                foreach (var value in Flush(token))
                    yield return value;
                blockCommentDepth = 1;
                index++;
                continue;
            }
            if (character == '"')
            {
                foreach (var value in Flush(token))
                    yield return value;
                inString = true;
                continue;
            }
            if (char.IsLetterOrDigit(character) || character is ':' or '-' or '_' or '?')
            {
                token.Append(character);
                continue;
            }
            foreach (var value in Flush(token))
                yield return value;
        }
        foreach (var value in Flush(token))
            yield return value;
    }

    private static IEnumerable<string> Flush(StringBuilder token)
    {
        if (token.Length == 0)
            yield break;
        var value = token.ToString();
        token.Clear();
        yield return value;
    }
}
