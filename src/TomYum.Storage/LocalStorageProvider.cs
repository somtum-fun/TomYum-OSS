namespace TomYum.Storage;

/// <summary>Objects as files under a folder (<see cref="StorageProviderOptions.Bucket"/> is the folder).</summary>
public sealed class LocalStorageProvider : IStorageProvider
{
    private readonly string _root;

    /// <summary>A provider over <paramref name="options"/>' folder (made if missing).</summary>
    public LocalStorageProvider(string name, StorageProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Name = name;
        _root = Path.GetFullPath(options.Bucket ?? throw new ArgumentException($"Storage provider {name}: Bucket (the folder) is required."));
        Directory.CreateDirectory(_root);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>The file for <paramref name="key"/>: always under the folder (a key can't climb out of it).</summary>
    public string PathOf(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var path = Path.GetFullPath(Path.Combine(_root, key.TrimStart('/')));
        if (!path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException($"Storage key '{key}' leaves the folder.", nameof(key));
        return path;
    }

    /// <inheritdoc />
    public Task<StorageObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var path = PathOf(key);
        if (!File.Exists(path))
            return Task.FromResult<StorageObject?>(null);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Task.FromResult<StorageObject?>(new StorageObject(stream, "application/octet-stream", stream.Length, null));
    }

    /// <inheritdoc />
    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = PathOf(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    /// <inheritdoc />
    public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        File.Delete(PathOf(key));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(File.Exists(PathOf(key)));

    /// <inheritdoc />
    public Task<Uri?> GetPresignedUrlAsync(string key, TimeSpan expiry, CancellationToken cancellationToken = default) => Task.FromResult<Uri?>(null);
}
