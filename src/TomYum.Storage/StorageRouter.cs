namespace TomYum.Storage;

/// <summary>
/// <see cref="IStorageRouter"/> over <see cref="StorageOptions"/>: builds every enabled provider once and resolves each
/// asset type's route (its own, else <see cref="StorageOptions.DefaultProviders"/>). A route naming an unknown or
/// disabled provider fails at construction, so a bad setting stops the server at startup, not at the first upload.
/// </summary>
public sealed class StorageRouter : IStorageRouter
{
    private readonly StorageOptions _options;
    private readonly Dictionary<string, IStorageProvider> _providers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The router for <paramref name="options"/>; <paramref name="http"/> carries the S3 providers' requests.</summary>
    public StorageRouter(StorageOptions options, HttpClient http, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);
        _options = options;
        foreach (var (name, provider) in options.Providers)
        {
            if (!provider.Enabled)
                continue;
            _providers[name] = provider.Kind switch
            {
                StorageProviderKind.Local => new LocalStorageProvider(name, provider),
                StorageProviderKind.CloudflareR2 or StorageProviderKind.AwsS3 or StorageProviderKind.OvhS3
                    => new S3StorageProvider(name, provider, http, time),
                StorageProviderKind.AzureBlob => new AzureBlobStorageProvider(name, provider),
                _ => throw new InvalidOperationException($"Storage provider {name}: {provider.Kind} isn't supported yet."),
            };
        }
        foreach (var type in Enum.GetValues<AssetType>())
            foreach (var name in Targets(type).Append(ReadName(type)).OfType<string>())
                if (!_providers.ContainsKey(name))
                    throw new InvalidOperationException($"Storage: {type} uses provider '{name}', which isn't configured or is disabled.");
    }

    /// <summary>Whether anything is stored at all.</summary>
    public bool Enabled => _options.Enabled && _providers.Count > 0;

    /// <inheritdoc />
    public IStorageProvider? ResolveRead(AssetType assetType) =>
        _options.Enabled && Route(assetType) is not { Enabled: false } && ReadName(assetType) is { } name ? _providers[name] : null;

    /// <inheritdoc />
    public IReadOnlyList<IStorageProvider> ResolveWrite(AssetType assetType) =>
        !_options.Enabled || Route(assetType) is { Enabled: false } ? [] : Targets(assetType).Select(n => _providers[n]).ToArray();

    /// <inheritdoc />
    public string StoreId(AssetType assetType)
    {
        if (ResolveRead(assetType) is not { } provider)
            return "-";
        var options = _options.Providers.First(p => string.Equals(p.Key, provider.Name, StringComparison.OrdinalIgnoreCase)).Value;
        return $"{provider.Name}|{options.Kind}|{options.Endpoint}|{options.Bucket}";
    }

    private AssetRoute? Route(AssetType type) => _options.Routes.TryGetValue(type, out var route) ? route : null;

    private IEnumerable<string> Targets(AssetType type) =>
        Route(type) is { Enabled: true, WriteTo.Count: > 0 } route ? route.WriteTo : _options.DefaultProviders;

    private string? ReadName(AssetType type) =>
        Route(type) is { Enabled: true } route && route.ReadFrom is { } read ? read : Targets(type).FirstOrDefault();
}
