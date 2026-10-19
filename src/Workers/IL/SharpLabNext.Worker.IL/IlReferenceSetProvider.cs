using System.Collections.Concurrent;
using System.Collections.Immutable;
using EleCho.ILSense;
using EleCho.ILSense.Contracts;
using EleCho.ILSense.Metadata;
using EleCho.ILSense.Metadata.Index;
using SharpLabNext.Contracts;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.IL;

public sealed record IlReferenceSetHealth(bool IsHealthy, string Message);

public sealed class IlReferenceSetProvider
{
    private const int MaxAssemblies = 1_024;
    private const long MaxAssemblyBytes = 64L * 1024 * 1024;
    private const long MaxTotalAssemblyBytes = 512L * 1024 * 1024;
    private readonly IReadOnlyDictionary<string, IlReferenceSetDefinition> _definitions;
    private readonly ConcurrentDictionary<string, Lazy<Task<IILMetadataCatalog>>> _catalogs = new(StringComparer.Ordinal);

    public IlReferenceSetProvider(IEnumerable<IlReferenceSetDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        _definitions = definitions.ToDictionary(static item => item.Id, StringComparer.Ordinal);
    }

    public IReadOnlyList<ReferenceSetInfo> Installed => _definitions.Values.OrderBy(static item => item.Id, StringComparer.Ordinal).Select(static item => new ReferenceSetInfo(item.Id, item.TargetFramework, item.FrameworkVersion)).ToArray();

    public IlReferenceSetDefinition Get(string id)
    {
        if (!_definitions.TryGetValue(id, out var definition))
            throw new IlReferenceSetUnavailableException($"Reference set '{id}' is not configured for this worker.");
        if (!Directory.Exists(definition.Path) || !File.Exists(Path.Combine(definition.Path, "System.Runtime.dll")))
            throw new IlReferenceSetUnavailableException($"Reference set '{id}' is unavailable.");
        return definition;
    }

    public async Task<IILMetadataCatalog> GetCatalogAsync(string id, CancellationToken cancellationToken)
    {
        var definition = Get(id);
        var lazy = _catalogs.GetOrAdd(id, _ => new Lazy<Task<IILMetadataCatalog>>(() => BuildCatalogAsync(definition), LazyThreadSafetyMode.ExecutionAndPublication));
        var task = lazy.Value;
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (!cancellationToken.IsCancellationRequested && task.IsFaulted)
        {
            _catalogs.TryRemove(new KeyValuePair<string, Lazy<Task<IILMetadataCatalog>>>(id, lazy));
            throw;
        }
    }

    public IlReferenceSetHealth CheckHealth()
    {
        if (_definitions.Count == 0)
            return new IlReferenceSetHealth(false, "No IL reference-set metadata is configured.");
        foreach (var definition in _definitions.Values)
        {
            try
            {
                _ = Get(definition.Id);
            }
            catch (IlReferenceSetUnavailableException exception)
            {
                return new IlReferenceSetHealth(false, exception.Message);
            }
        }
        return new IlReferenceSetHealth(true, $"{_definitions.Count} IL reference-set definition(s) are available.");
    }

    internal static string RuntimeApiPath(string referenceSetPath)
    {
        var installedPath = InstalledRuntimeApiPath(referenceSetPath);
        return File.Exists(installedPath) ? installedPath : typeof(SharpLab.Runtime.RuntimeServices).Assembly.Location;
    }

    private static async Task<IILMetadataCatalog> BuildCatalogAsync(IlReferenceSetDefinition definition)
    {
        var referenceRoot = Path.GetFullPath(definition.Path);
        var runtimeApiPath = RuntimeApiPath(referenceRoot);
        var paths = Directory.EnumerateFiles(referenceRoot, "*.dll", SearchOption.TopDirectoryOnly).Append(runtimeApiPath).Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(static path => path, StringComparer.Ordinal).ToArray();
        if (paths.Length == 0 || paths.Length > MaxAssemblies)
        {
            throw new IlReferenceSetUnavailableException($"Reference set '{definition.Id}' contains an unsupported number of metadata assemblies.");
        }
        var files = paths.Select(static path => new FileInfo(path)).ToArray();
        if (files.Any(static file => file.Length > MaxAssemblyBytes) || files.Sum(static file => file.Length) > MaxTotalAssemblyBytes)
        {
            throw new IlReferenceSetUnavailableException($"Reference set '{definition.Id}' exceeds the IL metadata catalog size limits.");
        }

        var allowedRoots = paths.Select(Path.GetDirectoryName).Where(static path => path is not null).Select(static path => Path.GetFullPath(path!)).Distinct(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
        var catalog = new ILMetadataCatalog(new AssemblyCatalogOptions { MaxAssemblyBytes = MaxAssemblyBytes, MaxTotalAssemblyBytes = MaxTotalAssemblyBytes, MaxAssemblies = MaxAssemblies, MaxImportDuration = TimeSpan.FromMinutes(2), MaxConcurrentImports = 2, MaxPendingImports = 8, UnknownReferenceSetBehavior = UnknownReferenceSetBehavior.Error, AllowedFileRoots = allowedRoots, RequireFileWithinAllowedRoot = true, LazyMemberIndexing = false });
        try
        {
            var handles = await catalog.AddRangeAsync(paths.Select(static path => (AssemblySource)new AssemblySource.File(path, Path.GetFileName(path))), new AssemblyImportOptions(IncludeCompilerGeneratedMembers: true), CancellationToken.None).ConfigureAwait(false);
            catalog.DefineReferenceSet(definition.Id, handles, cancellationToken: CancellationToken.None);
            return catalog;
        }
        catch (Exception exception) when (exception is MetadataImportException or IOException or UnauthorizedAccessException)
        {
            throw new IlReferenceSetUnavailableException($"Reference set '{definition.Id}' could not be indexed for IL language services.", exception);
        }
    }

    private static string InstalledRuntimeApiPath(string referenceSetPath) => Path.Combine(Path.GetFullPath(referenceSetPath), Path.GetFileName(typeof(SharpLab.Runtime.RuntimeServices).Assembly.Location));
}
