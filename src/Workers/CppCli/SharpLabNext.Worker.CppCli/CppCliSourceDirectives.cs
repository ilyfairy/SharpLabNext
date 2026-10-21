using System.Text.RegularExpressions;
using SharpLabNext.LanguageWorker.Sdk;

namespace SharpLabNext.Worker.CppCli;

/// <summary>
/// Keeps the compiler on the workspace file and compiler-provided headers: no computed, absolute or traversing includes, imports
/// or embeds. The check errs towards rejection instead of reproducing the preprocessor: it validates every place a directive can
/// start in the source as written and with backslash-newlines joined (strictly, and allowing trailing blanks), at the start of a
/// line and after each block comment end, and it rejects the constructs that reach a pragma or a file without a directive line.
/// </summary>
internal static partial class CppCliSourceDirectives
{
    private static readonly string[] RejectedConstructs = ["_Pragma", "__pragma", "__has_include", "##"];

    internal static void ValidateCompilerFileAccess(string source)
    {
        if (Trigraph().IsMatch(source))
            throw UnsafeDirective("Trigraph sequences are not supported.");
        // The pragma operators bypass directive lines, and token pasting could assemble them inside a macro.
        foreach (var construct in RejectedConstructs)
        {
            if (source.Contains(construct, StringComparison.Ordinal))
                throw UnsafeDirective($"{construct} is not available in the isolated C++/CLI compiler.");
        }

        foreach (var view in new[] { source, StrictLineSplice().Replace(source, string.Empty), LenientLineSplice().Replace(source, string.Empty) })
        {
            using var reader = new StringReader(view);
            while (reader.ReadLine() is { } line)
            {
                ValidateDirective(line);
                for (var end = line.IndexOf("*/", StringComparison.Ordinal); end >= 0; end = line.IndexOf("*/", end + 2, StringComparison.Ordinal))
                    ValidateDirective(line.AsSpan(end + 2));
            }
        }
    }

    private static void ValidateDirective(ReadOnlySpan<char> text)
    {
        var directive = text.TrimStart();
        if (directive.StartsWith("%:", StringComparison.Ordinal))
            throw UnsafeDirective("Alternative preprocessor directive tokens are not supported.");
        if (directive.IsEmpty || directive[0] != '#')
            return;

        directive = directive[1..].TrimStart();
        var nameLength = 0;
        while (nameLength < directive.Length && (char.IsAsciiLetter(directive[nameLength]) || directive[nameLength] == '_'))
        {
            nameLength++;
        }
        if (nameLength == 0)
            throw UnsafeDirective("Obfuscated preprocessor directives are not supported.");

        var name = directive[..nameLength];
        var argument = directive[nameLength..].Trim();
        if (name.Equals("include", StringComparison.OrdinalIgnoreCase) || name.Equals("include_next", StringComparison.OrdinalIgnoreCase))
        {
            ValidateLiteralFileOperand(argument, "include", allowDirectories: true);
            return;
        }
        if (name.Equals("using", StringComparison.OrdinalIgnoreCase))
        {
            ValidateLiteralFileOperand(argument, "using", allowDirectories: false);
            return;
        }
        if (name.Equals("import", StringComparison.OrdinalIgnoreCase) || name.Equals("embed", StringComparison.OrdinalIgnoreCase))
        {
            throw UnsafeDirective($"#{name.ToString()} is not available in the isolated C++/CLI compiler.");
        }
        if (name.Equals("pragma", StringComparison.OrdinalIgnoreCase))
        {
            var pragma = FirstIdentifier(argument);
            if (pragma.Equals("comment", StringComparison.OrdinalIgnoreCase) || pragma.Equals("include_alias", StringComparison.OrdinalIgnoreCase))
            {
                throw UnsafeDirective($"#pragma {pragma.ToString()} is not available in the isolated C++/CLI compiler.");
            }
        }
    }

    private static void ValidateLiteralFileOperand(ReadOnlySpan<char> argument, string directive, bool allowDirectories)
    {
        if (argument.Length < 3 || argument[0] is not ('<' or '"'))
            throw UnsafeDirective($"#{directive} requires a literal, relative file name.");
        var closing = argument[0] == '<' ? '>' : '"';
        var closingIndex = argument[1..].IndexOf(closing);
        if (closingIndex < 1)
            throw UnsafeDirective($"#{directive} requires a bounded literal file name.");
        closingIndex++;
        if (!argument[(closingIndex + 1)..].TrimStart().IsEmpty &&
            !argument[(closingIndex + 1)..].TrimStart().StartsWith("//", StringComparison.Ordinal))
        {
            throw UnsafeDirective($"#{directive} contains an unsupported trailing token.");
        }

        var path = argument[1..closingIndex];
        if (path.IsEmpty || path.Length > 200 || path.Contains('\0') || path.Contains('\\') || path.Contains(':') || path[0] == '/' || path.ToString().Split('/').Any(static segment => segment is "" or "." or "..") || (!allowDirectories && path.Contains('/')))
        {
            throw UnsafeDirective($"#{directive} can only access a safe compiler-provided file name.");
        }
        foreach (var character in path)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-' or '+' or '/'))
            {
                throw UnsafeDirective($"#{directive} contains an unsupported file name.");
            }
        }
    }

    private static ReadOnlySpan<char> FirstIdentifier(ReadOnlySpan<char> value)
    {
        value = value.TrimStart();
        var length = 0;
        while (length < value.Length && (char.IsAsciiLetter(value[length]) || value[length] == '_'))
        {
            length++;
        }
        return value[..length];
    }

    private static LanguageWorkerRequestException UnsafeDirective(string message) =>
        Invalid("unsafe-source-directive", message);

    private static LanguageWorkerRequestException Invalid(string code, string message, int statusCode = StatusCodes.Status400BadRequest) => new(code, message, statusCode);

    [GeneratedRegex(@"\?\?[=/'()!<>\-]")]
    private static partial Regex Trigraph();

    [GeneratedRegex(@"\\(\r\n|\n|\r)")]
    private static partial Regex StrictLineSplice();

    [GeneratedRegex(@"\\[ \t\f\v]*(\r\n|\n|\r)")]
    private static partial Regex LenientLineSplice();
}
