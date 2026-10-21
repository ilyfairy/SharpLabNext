using System.Text;
using SharpLabNext.Contracts;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.Lisp;

/// <summary>Execution is offline: forms that would fetch packages are rejected before the compiler sees them.</summary>
internal static class LispSourcePolicy
{
    private static readonly string[] ForbiddenTokens = ["nuget:require", "nuget:resolve", "ql:quickload", "quicklisp"];

    public static void Validate(string source)
    {
        foreach (var token in ReadTokens(source))
        {
            var lower = token.ToLowerInvariant();
            if (ForbiddenTokens.Any(lower.Contains))
                throw new LanguageWorkerRequestException("invalid-workspace", $"Lisp form '{token}' is unavailable because execution is offline.");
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
