using System.Collections.ObjectModel;
using System.Text;

namespace SharpLabNext.Gateway;

public sealed record ArtifactWorkerEndpoint(string WorkerId, Uri BaseAddress, string ExpectedReleaseId, string? ExpectedWorkerImageId, string? ServiceToken)
{
    // Formatting this record (a log message, an exception) must not write its secrets.
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(System.Globalization.CultureInfo.InvariantCulture, $"WorkerId = {WorkerId}, BaseAddress = {BaseAddress}, ExpectedReleaseId = {ExpectedReleaseId}, ExpectedWorkerImageId = {ExpectedWorkerImageId}");
        return true;
    }
}

public sealed class ArtifactWorkerEndpointRegistry
{
    private readonly ReadOnlyDictionary<string, ArtifactWorkerEndpoint> _endpoints;

    public ArtifactWorkerEndpointRegistry(IEnumerable<ArtifactWorkerEndpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var map = endpoints.ToDictionary(static endpoint => endpoint.WorkerId, StringComparer.Ordinal);
        _endpoints = new ReadOnlyDictionary<string, ArtifactWorkerEndpoint>(map);
    }

    public bool TryGet(string workerId, out ArtifactWorkerEndpoint? endpoint) =>
        _endpoints.TryGetValue(workerId, out endpoint);

    public IReadOnlyCollection<ArtifactWorkerEndpoint> Endpoints => _endpoints.Values;

    public static ArtifactWorkerEndpointRegistry FromConfiguration(IConfiguration configuration, string releaseId, IEnumerable<string> catalogWorkerIds, string? defaultServiceToken = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseId);
        ArgumentNullException.ThrowIfNull(catalogWorkerIds);
        var allowedWorkerIds = catalogWorkerIds.ToHashSet(StringComparer.Ordinal);
        var endpoints = new List<ArtifactWorkerEndpoint>();
        var configured = configuration.GetSection("Services:ArtifactWorkers");
        foreach (var child in configured.GetChildren())
        {
            if (!allowedWorkerIds.Contains(child.Key))
            {
                throw new InvalidOperationException($"Services:ArtifactWorkers:{child.Key} does not match a workerId in the active catalog.");
            }
        }

        // With Services:WorkerAddressTemplate (for example http://worker-{workerId}:8080) every catalog worker is reachable by
        // convention; Services:ArtifactWorkers:<workerId>:BaseAddress still overrides one worker.
        var addressTemplate = NullIfWhiteSpace(configuration["Services:WorkerAddressTemplate"]);
        foreach (var workerId in allowedWorkerIds.Order(StringComparer.Ordinal))
        {
            var child = configured.GetSection(workerId);
            var address = NullIfWhiteSpace(child["BaseAddress"]) ?? addressTemplate?.Replace("{workerId}", workerId, StringComparison.Ordinal);
            // A worker with no address and no section stays unconfigured; a section without BaseAddress is still rejected.
            if (address is null && !child.Exists())
                continue;
            endpoints.Add(new ArtifactWorkerEndpoint(workerId, ParseBaseAddress(address, $"Services:ArtifactWorkers:{workerId}:BaseAddress"), releaseId, NullIfWhiteSpace(child["ExpectedWorkerImageId"]), ReadServiceToken(child, workerId) ?? defaultServiceToken));
        }
        return new ArtifactWorkerEndpointRegistry(endpoints);
    }

    private static Uri ParseBaseAddress(string? value, string configurationKey)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException($"{configurationKey} must be an absolute HTTP(S) service URI without credentials, query, or fragment.");
        }
        return uri;
    }

    private static string? ReadServiceToken(IConfigurationSection section, string workerId)
    {
        var tokenFile = NullIfWhiteSpace(section["ServiceTokenFile"]);
        var token = NullIfWhiteSpace(section["ServiceToken"]);
        if (tokenFile is not null)
        {
            var fullPath = Path.GetFullPath(tokenFile);
            if (!File.Exists(fullPath))
                throw new InvalidOperationException($"The service token file for artifact worker '{workerId}' does not exist.");
            token = NullIfWhiteSpace(File.ReadAllText(fullPath));
        }
        if (token is { Length: > 8192 })
            throw new InvalidOperationException($"The service token for artifact worker '{workerId}' is too large.");
        return token;
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
