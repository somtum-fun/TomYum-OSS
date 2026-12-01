using System.Text;
using TomYum.Storage;
using Xunit;

namespace TomYum.Storage.Tests;

/// <summary>Needs an S3-compatible store in <c>TOMYUM_TEST_S3</c> (<c>endpoint|bucket|access key|secret key</c>, e.g. a throwaway MinIO).</summary>
public sealed class S3FactAttribute : FactAttribute
{
    public const string EnvVar = "TOMYUM_TEST_S3";

    public S3FactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVar)))
            Skip = $"Set {EnvVar} to endpoint|bucket|access key|secret key of a throwaway S3-compatible store.";
    }
}

/// <summary>
/// Needs an Azure Blob endpoint in <c>TOMYUM_TEST_AZURE</c> (<c>endpoint|account|key</c>, e.g. Azurite:
/// <c>http://127.0.0.1:10000/devstoreaccount1|devstoreaccount1|&lt;Azurite's well-known key&gt;</c>).
/// </summary>
public sealed class AzureFactAttribute : FactAttribute
{
    public const string EnvVar = "TOMYUM_TEST_AZURE";

    public AzureFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVar)))
            Skip = $"Set {EnvVar} to endpoint|account|key of a throwaway Azure Blob store (Azurite).";
    }
}

public sealed class StorageProviderTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "tomyum-storage-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private static async Task RoundTripAsync(IStorageProvider provider)
    {
        var key = $"replays/test {Guid.NewGuid():N}+é.osr";
        Assert.False(await provider.ExistsAsync(key));
        Assert.Null(await provider.GetAsync(key));

        await provider.PutAsync(key, new MemoryStream(Encoding.UTF8.GetBytes("replay bytes")), "application/octet-stream");
        Assert.True(await provider.ExistsAsync(key));
        var stored = await provider.GetAsync(key);
        Assert.NotNull(stored);
        using (var reader = new StreamReader(stored!.Content))
            Assert.Equal("replay bytes", await reader.ReadToEndAsync());

        await provider.PutAsync(key, new MemoryStream("again"u8.ToArray()), "application/octet-stream"); // overwrite
        using (var reader = new StreamReader((await provider.GetAsync(key))!.Content))
            Assert.Equal("again", await reader.ReadToEndAsync());

        await provider.DeleteAsync(key);
        Assert.False(await provider.ExistsAsync(key));
        await provider.DeleteAsync(key); // gone already: fine
    }

    [Fact]
    public async Task Local_StoresReadsAndDeletes()
    {
        var provider = new LocalStorageProvider("local", new StorageProviderOptions { Kind = StorageProviderKind.Local, Bucket = _folder });
        await RoundTripAsync(provider);
        Assert.Throws<ArgumentException>(() => provider.PathOf("../outside"));
        Assert.Null(await provider.GetPresignedUrlAsync("x", TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Router_FollowsRoutes_AndRefusesUnknownProviders()
    {
        var options = new StorageOptions();
        options.Providers["disk"] = new StorageProviderOptions { Kind = StorageProviderKind.Local, Bucket = _folder };
        options.Providers["disk2"] = new StorageProviderOptions { Kind = StorageProviderKind.Local, Bucket = Path.Combine(_folder, "2") };
        options.DefaultProviders.Add("disk");
        var replays = new AssetRoute { ReadFrom = "disk2" };
        replays.WriteTo.Add("disk");
        replays.WriteTo.Add("disk2");
        options.Routes[AssetType.Replay] = replays;
        options.Routes[AssetType.Avatar] = new AssetRoute { Enabled = false };
        using var http = new HttpClient();
        var router = new StorageRouter(options, http);

        Assert.Equal("disk2", router.ResolveRead(AssetType.Replay)!.Name);
        Assert.Equal(["disk", "disk2"], router.ResolveWrite(AssetType.Replay).Select(p => p.Name));
        Assert.Equal("disk", router.ResolveRead(AssetType.Screenshot)!.Name);
        Assert.Null(router.ResolveRead(AssetType.Avatar));
        Assert.Empty(router.ResolveWrite(AssetType.Avatar));

        options.DefaultProviders.Add("nowhere");
        Assert.Throws<InvalidOperationException>(() => new StorageRouter(options, http));
    }

    [AzureFact]
    public async Task AzureBlob_StoresReadsDeletesAndPresigns_WithAKeyOrAConnectionString()
    {
        var parts = Environment.GetEnvironmentVariable(AzureFactAttribute.EnvVar)!.Split('|');
        var container = "tomyum-test-" + Guid.NewGuid().ToString("N")[..12];
        var service = new Azure.Storage.Blobs.BlobServiceClient(new Uri(parts[0]), new Azure.Storage.StorageSharedKeyCredential(parts[1], parts[2]));
        await service.CreateBlobContainerAsync(container);
        try
        {
            var provider = new AzureBlobStorageProvider("azure", new StorageProviderOptions
            {
                Kind = StorageProviderKind.AzureBlob, Endpoint = parts[0], Bucket = container, AccessKey = parts[1], SecretKey = parts[2],
            });
            await RoundTripAsync(provider);

            await provider.PutAsync("presign/check.txt", new MemoryStream("public"u8.ToArray()), "text/plain");
            using var http = new HttpClient();
            var url = await provider.GetPresignedUrlAsync("presign/check.txt", TimeSpan.FromMinutes(5));
            Assert.Equal("public", await http.GetStringAsync(url));
            Assert.Equal("text/plain", (await provider.GetAsync("presign/check.txt"))!.ContentType);

            // The same container through a connection string.
            var byConnection = new AzureBlobStorageProvider("azure2", new StorageProviderOptions
            {
                Kind = StorageProviderKind.AzureBlob, Bucket = container,
                ConnectionString = $"DefaultEndpointsProtocol=http;AccountName={parts[1]};AccountKey={parts[2]};BlobEndpoint={parts[0]};",
            });
            Assert.True(await byConnection.ExistsAsync("presign/check.txt"));
            await byConnection.DeleteAsync("presign/check.txt");
            Assert.False(await provider.ExistsAsync("presign/check.txt"));
        }
        finally
        {
            await service.DeleteBlobContainerAsync(container);
        }
    }

    [S3Fact]
    public async Task S3_StoresReadsDeletesAndPresigns()
    {
        var parts = Environment.GetEnvironmentVariable(S3FactAttribute.EnvVar)!.Split('|');
        using var http = new HttpClient();
        var provider = new S3StorageProvider("s3", new StorageProviderOptions
        {
            Kind = StorageProviderKind.CloudflareR2, Endpoint = parts[0], Bucket = parts[1], AccessKey = parts[2], SecretKey = parts[3],
        }, http);
        await RoundTripAsync(provider);

        await provider.PutAsync("presign/check.txt", new MemoryStream("public"u8.ToArray()), "text/plain");
        var url = await provider.GetPresignedUrlAsync("presign/check.txt", TimeSpan.FromMinutes(5));
        Assert.Equal("public", await http.GetStringAsync(url));
        await provider.DeleteAsync("presign/check.txt");

        var wrong = new S3StorageProvider("s3", new StorageProviderOptions
        {
            Kind = StorageProviderKind.CloudflareR2, Endpoint = parts[0], Bucket = parts[1], AccessKey = parts[2], SecretKey = "wrong",
        }, http);
        await Assert.ThrowsAsync<HttpRequestException>(() => wrong.ExistsAsync("anything"));
    }
}
