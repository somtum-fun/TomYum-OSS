using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;

namespace TomYum.Storage;

/// <summary>
/// Azure Blob Storage: one container (<see cref="StorageProviderOptions.Bucket"/>), objects as block blobs named by
/// their key. Credentials: a connection string (<see cref="StorageProviderOptions.ConnectionString"/>, with an account
/// key or a SAS), or <see cref="StorageProviderOptions.Endpoint"/> (<c>https://{account}.blob.core.windows.net</c>, or
/// Azurite's) with the account name in <see cref="StorageProviderOptions.AccessKey"/> and its key in
/// <see cref="StorageProviderOptions.SecretKey"/>. Same behaviour as the S3 provider: a missing object reads as
/// <c>null</c>, deleting one is a no-op, presigned links are SAS URLs when the credentials can sign them.
/// </summary>
public sealed class AzureBlobStorageProvider : IStorageProvider
{
    private readonly BlobContainerClient _container;
    private readonly Uri? _publicBase;

    /// <summary>A provider for <paramref name="options"/> (Bucket and either ConnectionString or Endpoint + AccessKey + SecretKey are needed).</summary>
    public AzureBlobStorageProvider(string name, StorageProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Name = name;
        var container = options.Bucket ?? throw new ArgumentException($"Storage provider {name}: Bucket (the container) is required.");
        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            _container = new BlobContainerClient(options.ConnectionString, container);
        }
        else
        {
            var endpoint = options.Endpoint ?? throw new ArgumentException($"Storage provider {name}: ConnectionString, or Endpoint + AccessKey + SecretKey, is required.");
            var account = options.AccessKey ?? throw new ArgumentException($"Storage provider {name}: AccessKey (the account name) is required.");
            var key = options.SecretKey ?? throw new ArgumentException($"Storage provider {name}: SecretKey (the account key) is required.");
            _container = new BlobContainerClient(new Uri(endpoint.TrimEnd('/') + "/" + container), new StorageSharedKeyCredential(account, key));
        }
        _publicBase = string.IsNullOrWhiteSpace(options.PublicBaseUrl) ? null : new Uri(options.PublicBaseUrl.TrimEnd('/') + "/");
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public async Task<StorageObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await _container.GetBlobClient(key).DownloadStreamingAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var details = response.Value.Details;
            return new StorageObject(response.Value.Content, details.ContentType ?? "application/octet-stream", details.ContentLength, details.ETag.ToString());
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        await _container.GetBlobClient(key).UploadAsync(content, new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = contentType },
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        await _container.GetBlobClient(key).DeleteIfExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
        (await _container.GetBlobClient(key).ExistsAsync(cancellationToken).ConfigureAwait(false)).Value;

    /// <inheritdoc />
    public Task<Uri?> GetPresignedUrlAsync(string key, TimeSpan expiry, CancellationToken cancellationToken = default)
    {
        var blob = _container.GetBlobClient(key);
        if (!blob.CanGenerateSasUri)
            return Task.FromResult<Uri?>(null);
        var sas = blob.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow + expiry);
        // A CDN in front of the container: its host, the SAS query kept.
        if (_publicBase is not null)
            sas = new Uri(_publicBase, Uri.EscapeDataString(key).Replace("%2F", "/", StringComparison.Ordinal) + sas.Query);
        return Task.FromResult<Uri?>(sas);
    }
}
