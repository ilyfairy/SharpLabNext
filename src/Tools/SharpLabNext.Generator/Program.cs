// Generates every derived registration file from the hand-maintained inputs:
//   profiles/versions.json, profiles/catalog-source.json, profiles/runtime-templates/*.json,
//   Directory.Packages.props and the worker descriptors (src/Workers/*/worker*.json, samples/Languages/worker*.json).
// Usage: dotnet run --project src/Tools/SharpLabNext.Generator [-- --check]
// --check fails when a generated file is missing or differs from what the inputs produce.
using SharpLabNext.Generator;

var check = args.Contains("--check", StringComparer.Ordinal);
var root = RepositoryRoot.Find(AppContext.BaseDirectory);
OutputSet outputs;
try
{
    outputs = Generator.Run(root);
}
catch (InvalidDataException exception)
{
    Console.Error.WriteLine(exception.Message);
    return 1;
}

var stale = outputs.Compare(root);
if (check)
{
    foreach (var path in stale)
        Console.Error.WriteLine($"Out of date: {path}");
    if (stale.Count > 0)
        Console.Error.WriteLine("Run: dotnet run --project src/Tools/SharpLabNext.Generator");
    return stale.Count == 0 ? 0 : 1;
}

outputs.Write(root);
Console.WriteLine(stale.Count == 0 ? "Generated files are up to date." : $"Updated {stale.Count} file(s).");
return 0;
