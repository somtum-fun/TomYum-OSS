using TomYum.Storage;
using Xunit;

namespace TomYum.Storage.Tests;

/// <summary><see cref="IStorageRouter.StoreId"/>: what the backfills remember they've filled.</summary>
public sealed class StoreIdTests
{
    private static StorageRouter Router(string bucket, string endpoint = "https://s3.example", string secret = "very-secret")
    {
        var options = new StorageOptions();
        options.Providers["s3"] = new StorageProviderOptions
        {
            Kind = StorageProviderKind.AwsS3, Endpoint = endpoint, Bucket = bucket, AccessKey = "key-id", SecretKey = secret,
        };
        options.DefaultProviders.Add("s3");
        return new StorageRouter(options, new HttpClient());
    }

    [Fact]
    public void AnotherBucketOrEndpoint_UnderTheSameName_IsAnotherStore()
    {
        var first = Router("tomyum").StoreId(AssetType.Replay);

        Assert.Equal(first, Router("tomyum").StoreId(AssetType.Replay));
        Assert.NotEqual(first, Router("tomyum-r2").StoreId(AssetType.Replay));
        Assert.NotEqual(first, Router("tomyum", endpoint: "https://r2.example").StoreId(AssetType.Replay));
    }

    [Fact]
    public void NeverHoldsAKey()
    {
        var id = Router("tomyum").StoreId(AssetType.Replay);

        Assert.DoesNotContain("very-secret", id, StringComparison.Ordinal);
        Assert.DoesNotContain("key-id", id, StringComparison.Ordinal);
    }

    [Fact]
    public void NothingStored_IsADash()
    {
        var options = new StorageOptions();
        options.Providers["s3"] = new StorageProviderOptions { Kind = StorageProviderKind.Local, Bucket = Path.GetTempPath() };
        options.DefaultProviders.Add("s3");
        options.Routes[AssetType.Avatar] = new AssetRoute { Enabled = false };

        Assert.Equal("-", new StorageRouter(options, new HttpClient()).StoreId(AssetType.Avatar));
    }
}
