namespace Audorix.Platform.Api.Storage;

public sealed class PlatformFileExplorerConnectorRegistry
{
    private readonly IReadOnlyDictionary<string, IPlatformFileExplorerConnector> _connectors;

    public PlatformFileExplorerConnectorRegistry(IEnumerable<IPlatformFileExplorerConnector> connectors,
        PlatformObjectStorageProviderRegistry objectStorage)
    {
        var registered = connectors.ToDictionary(connector => connector.ProviderId, StringComparer.OrdinalIgnoreCase);
        var collision = registered.Keys.FirstOrDefault(id => objectStorage.TryResolve(id, out _));
        if (collision is not null) throw new InvalidOperationException($"File explorer connector ID '{collision}' conflicts with a managed object-storage provider ID.");
        if (registered.Any(entry => string.IsNullOrWhiteSpace(entry.Key) || entry.Key.Length > 80 ||
            string.IsNullOrWhiteSpace(entry.Value.DisplayName) || entry.Value.DisplayName.Length > 120))
            throw new InvalidOperationException("File explorer connector IDs must be 1 to 80 characters.");
        _connectors = registered;
    }

    public IReadOnlyCollection<IPlatformFileExplorerConnector> Connectors => _connectors.Values.ToArray();
    public bool TryResolve(string providerId, out IPlatformFileExplorerConnector connector) => _connectors.TryGetValue(providerId, out connector!);
}

public static class PlatformFileExplorerConnectorRegistration
{
    /// <summary>Register a host application's external repository adapter with the modular monolith.</summary>
    public static WebApplicationBuilder AddPlatformFileExplorerConnector<TConnector>(this WebApplicationBuilder builder)
        where TConnector : class, IPlatformFileExplorerConnector
    {
        builder.Services.AddScoped<IPlatformFileExplorerConnector, TConnector>();
        return builder;
    }
}
