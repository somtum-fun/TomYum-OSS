using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace TomYum.Storage;

/// <summary>
/// An S3-compatible object store: Cloudflare R2, AWS S3, OVH, MinIO. Path-style requests
/// (<c>{Endpoint}/{Bucket}/{key}</c>) signed with AWS Signature V4 and an unsigned payload, the subset every one of
/// them accepts (no SDK, so no checksum headers some of them refuse).
/// </summary>
public sealed class S3StorageProvider : IStorageProvider
{
    private const string Service = "s3";
    private const string UnsignedPayload = "UNSIGNED-PAYLOAD";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _bucket;
    private readonly string _region;
    private readonly string _accessKey;
    private readonly string _secretKey;
    private readonly TimeProvider _time;

    /// <summary>A provider for <paramref name="options"/> (Endpoint, Bucket, AccessKey and SecretKey are needed; Region defaults to <c>auto</c>).</summary>
    public S3StorageProvider(string name, StorageProviderOptions options, HttpClient http, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);
        Name = name;
        _http = http;
        _endpoint = new Uri((options.Endpoint ?? throw new ArgumentException($"Storage provider {name}: Endpoint is required.")).TrimEnd('/') + "/");
        _bucket = options.Bucket ?? throw new ArgumentException($"Storage provider {name}: Bucket is required.");
        _region = string.IsNullOrWhiteSpace(options.Region) ? "auto" : options.Region;
        _accessKey = options.AccessKey ?? throw new ArgumentException($"Storage provider {name}: AccessKey is required.");
        _secretKey = options.SecretKey ?? throw new ArgumentException($"Storage provider {name}: SecretKey is required.");
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public async Task<StorageObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        using var request = Signed(HttpMethod.Get, key);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }
        await EnsureAsync(response, "GET", key, cancellationToken).ConfigureAwait(false);
        var content = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return new StorageObject(new OwningStream(content, response),
            response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream",
            response.Content.Headers.ContentLength, response.Headers.ETag?.Tag);
    }

    /// <inheritdoc />
    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        using var request = Signed(HttpMethod.Put, key);
        request.Content = new StreamContent(content);
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        if (content.CanSeek)
            request.Content.Headers.ContentLength = content.Length - content.Position;
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureAsync(response, "PUT", key, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        using var request = Signed(HttpMethod.Delete, key);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
            await EnsureAsync(response, "DELETE", key, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        using var request = Signed(HttpMethod.Head, key);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        await EnsureAsync(response, "HEAD", key, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc />
    public Task<Uri?> GetPresignedUrlAsync(string key, TimeSpan expiry, CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        var date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var uri = ObjectUri(key);
        var scope = $"{date}/{_region}/{Service}/aws4_request";
        var seconds = (int)Math.Clamp(expiry.TotalSeconds, 1, 604800);
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["X-Amz-Algorithm"] = "AWS4-HMAC-SHA256",
            ["X-Amz-Credential"] = $"{_accessKey}/{scope}",
            ["X-Amz-Date"] = amzDate,
            ["X-Amz-Expires"] = seconds.ToString(CultureInfo.InvariantCulture),
            ["X-Amz-SignedHeaders"] = "host",
        };
        var canonicalQuery = string.Join('&', query.Select(kv => $"{Encode(kv.Key)}={Encode(kv.Value)}"));
        var canonical = $"GET\n{uri.AbsolutePath}\n{canonicalQuery}\nhost:{HostOf(uri)}\n\nhost\n{UnsignedPayload}";
        var signature = Sign(date, $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}");
        return Task.FromResult<Uri?>(new Uri($"{uri.GetLeftPart(UriPartial.Path)}?{canonicalQuery}&X-Amz-Signature={signature}"));
    }

    private Uri ObjectUri(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var path = string.Join('/', key.TrimStart('/').Split('/').Select(Encode));
        return new Uri(_endpoint, $"{Encode(_bucket)}/{path}");
    }

    private HttpRequestMessage Signed(HttpMethod method, string key)
    {
        var uri = ObjectUri(key);
        var now = _time.GetUtcNow();
        var date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var host = HostOf(uri);
        var canonical = $"{method.Method}\n{uri.AbsolutePath}\n\nhost:{host}\nx-amz-content-sha256:{UnsignedPayload}\nx-amz-date:{amzDate}\n\n"
                        + $"host;x-amz-content-sha256;x-amz-date\n{UnsignedPayload}";
        var scope = $"{date}/{_region}/{Service}/aws4_request";
        var signature = Sign(date, $"AWS4-HMAC-SHA256\n{amzDate}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))}");

        var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", UnsignedPayload);
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={_accessKey}/{scope}, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature={signature}");
        return request;
    }

    private string Sign(string date, string stringToSign)
    {
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes("AWS4" + _secretKey), Encoding.UTF8.GetBytes(date));
        key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(_region));
        key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Service));
        key = HMACSHA256.HashData(key, "aws4_request"u8.ToArray());
        return Hex(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(stringToSign)));
    }

    private static string HostOf(Uri uri) => uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    // RFC 3986 unreserved characters stay; everything else is %XX (S3's canonical encoding).
    private static string Encode(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~')
                sb.Append(c);
            else
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string verb, string key, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;
        var body = response.Content is null ? string.Empty : await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        response.Dispose();
        throw new HttpRequestException($"{verb} {key}: HTTP {(int)response.StatusCode} {body[..Math.Min(body.Length, 300)]}", null, response.StatusCode);
    }

    // The response stays open while its body is read, and closes with it.
    private sealed class OwningStream(Stream inner, IDisposable owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
