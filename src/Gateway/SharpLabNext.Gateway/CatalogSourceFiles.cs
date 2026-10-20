using SharpLabNext.Catalog;

namespace SharpLabNext.Gateway;

/// <summary>Recognizes source files by the extensions the Catalog declares for each language.</summary>
public sealed class CatalogSourceFiles(CatalogDocument catalog)
{
    // Longest first, so a language declaring ".fsx" is never shadowed by one declaring ".x".
    private readonly (string Extension, string LanguageId)[] _extensions = catalog.Languages
        .SelectMany(static language => language.Extensions.Select(extension => (extension, language.Id)))
        .OrderByDescending(static item => item.extension.Length)
        .ToArray();

    public string? LanguageFor(string path) => _extensions.FirstOrDefault(item => path.EndsWith(item.Extension, StringComparison.OrdinalIgnoreCase)).LanguageId;

    public bool IsSource(string path) => LanguageFor(path) is not null;
}
