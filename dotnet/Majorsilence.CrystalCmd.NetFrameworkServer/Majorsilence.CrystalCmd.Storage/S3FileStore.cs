using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Majorsilence.CrystalCmd.Storage
{
    public sealed class S3FileStoreOptions
    {
        /// <summary>Host and optional port, e.g. <c>s3.us-east-1.amazonaws.com</c> or <c>minio:9000</c>.</summary>
        public string Endpoint { get; set; } = "";
        public string Bucket { get; set; } = "";
        public string AccessKey { get; set; } = "";
        public string SecretKey { get; set; } = "";
        public string Region { get; set; } = "us-east-1";
        public bool Secure { get; set; } = true;

        /// <summary>
        /// <c>https://endpoint/bucket/key</c> when true (MinIO and most S3-compatible stores);
        /// <c>https://bucket.endpoint/key</c> when false (AWS's preferred form).
        /// </summary>
        public bool PathStyle { get; set; } = true;

        /// <summary>
        /// The size of each part of a multipart upload, and so the memory one upload holds.
        /// S3 allows at most 10,000 parts, so this also caps one file at 10,000 × part size.
        /// </summary>
        public int PartSizeBytes { get; set; } = 16 * 1024 * 1024;

        /// <summary>Downloads are made of ranged requests of this size, each retried on its own.</summary>
        public int DownloadChunkBytes { get; set; } = 64 * 1024 * 1024;

        /// <summary>Create the bucket on first use when it does not exist.</summary>
        public bool CreateBucket { get; set; }

        /// <summary>Attempts per request before a transient failure is given up on.</summary>
        public int MaxAttempts { get; set; } = 4;

        /// <summary>Time allowed for one request: one part, one download chunk, one listing page.</summary>
        public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromMinutes(10);

        public static S3FileStoreOptions FromSettings(Dictionary<string, string> settings)
        {
            const string p = FileStoreFactory.S3;
            var options = new S3FileStoreOptions
            {
                Endpoint = FileStoreFactory.Require(settings, "endpoint", p),
                Bucket = FileStoreFactory.Require(settings, "bucket", p),
                AccessKey = FileStoreFactory.Require(settings, "accesskey", p),
                SecretKey = FileStoreFactory.Require(settings, "secretkey", p),
                Region = FileStoreFactory.Get(settings, "region") ?? "us-east-1",
                Secure = FileStoreFactory.GetBool(settings, "secure", true),
                PathStyle = FileStoreFactory.GetBool(settings, "pathstyle", true),
                CreateBucket = FileStoreFactory.GetBool(settings, "createbucket", false),
                PartSizeBytes = FileStoreFactory.GetInt(settings, "partsizemb", 16) * 1024 * 1024,
                DownloadChunkBytes = FileStoreFactory.GetInt(settings, "downloadchunkmb", 64) * 1024 * 1024,
            };
            return options;
        }
    }

    /// <summary>
    /// An S3-compatible object store (AWS S3, MinIO, and the S3 APIs of other clouds), spoken
    /// to with HttpClient and AWS Signature Version 4: no SDK. Uploads stream in parts of
    /// <see cref="S3FileStoreOptions.PartSizeBytes"/>, so memory stays at one part whatever
    /// the file's size; downloads are ranged requests that resume where a failure stopped.
    /// </summary>
    public sealed class S3FileStore : IFileStore
    {
        private const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        private const int MinPartSize = 5 * 1024 * 1024;

        private readonly S3FileStoreOptions _options;
        private readonly HttpClient _http;
        private readonly SemaphoreSlim _bucketLock = new SemaphoreSlim(1, 1);
        private bool _bucketEnsured;

        public S3FileStore(S3FileStoreOptions options, HttpMessageHandler? handler = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.Endpoint)) throw new ArgumentException("Endpoint is required.", nameof(options));
            if (string.IsNullOrWhiteSpace(options.Bucket)) throw new ArgumentException("Bucket is required.", nameof(options));
            if (string.IsNullOrWhiteSpace(options.AccessKey) || string.IsNullOrWhiteSpace(options.SecretKey))
                throw new ArgumentException("AccessKey and SecretKey are required.", nameof(options));
            if (options.PartSizeBytes < MinPartSize)
                throw new ArgumentException($"PartSizeBytes must be at least {MinPartSize} (S3's minimum part size).", nameof(options));
            if (options.DownloadChunkBytes <= 0)
                throw new ArgumentException("DownloadChunkBytes must be positive.", nameof(options));

            _http = handler == null ? new HttpClient() : new HttpClient(handler);
            // Each request is bounded by RequestTimeout below; the client's own timeout would
            // otherwise cut a slow part or chunk at 100 seconds.
            _http.Timeout = Timeout.InfiniteTimeSpan;
        }

        // ---------------------------------------------------------------- upload

        public async Task UploadAsync(string key, Stream content, CancellationToken cancellationToken = default)
        {
            FileStoreKey.Validate(key);
            if (content == null) throw new ArgumentNullException(nameof(content));
            await EnsureBucketAsync(cancellationToken).ConfigureAwait(false);

            var buffer = new byte[_options.PartSizeBytes];
            int filled = await FillAsync(content, buffer, cancellationToken).ConfigureAwait(false);
            if (filled < buffer.Length)
            {
                // The whole file fits in one part: one PUT.
                await PutObjectAsync(key, buffer, filled, cancellationToken).ConfigureAwait(false);
                return;
            }

            string uploadId = await InitiateMultipartAsync(key, cancellationToken).ConfigureAwait(false);
            var etags = new List<string>();
            try
            {
                int partNumber = 1;
                while (filled > 0)
                {
                    if (partNumber > 10000)
                        throw new IOException($"'{key}' needs more than 10,000 parts of {_options.PartSizeBytes} bytes; raise the part size.");
                    etags.Add(await UploadPartAsync(key, uploadId, partNumber, buffer, filled, cancellationToken).ConfigureAwait(false));
                    partNumber++;
                    filled = await FillAsync(content, buffer, cancellationToken).ConfigureAwait(false);
                }
                await CompleteMultipartAsync(key, uploadId, etags, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                try { await AbortMultipartAsync(key, uploadId).ConfigureAwait(false); }
                catch { /* the bucket's lifecycle rule reaps an upload left incomplete */ }
                throw;
            }
        }

        private static async Task<int> FillAsync(Stream content, byte[] buffer, CancellationToken ct)
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await content.ReadAsync(buffer, total, buffer.Length - total, ct).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }
            return total;
        }

        private async Task PutObjectAsync(string key, byte[] buffer, int count, CancellationToken ct)
        {
            string hash = Sha256Hex(buffer, 0, count);
            using var response = await SendAsync(() =>
            {
                var request = BuildRequest(HttpMethod.Put, key, null, hash);
                request.Content = new ByteArrayContent(buffer, 0, count);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return request;
            }, ct).ConfigureAwait(false);
            await EnsureSuccessAsync(response, "PUT", key).ConfigureAwait(false);
        }

        private async Task<string> InitiateMultipartAsync(string key, CancellationToken ct)
        {
            using var response = await SendAsync(() =>
            {
                var request = BuildRequest(HttpMethod.Post, key, new SortedDictionary<string, string>(StringComparer.Ordinal) { ["uploads"] = "" }, EmptySha256);
                request.Content = new ByteArrayContent(Array.Empty<byte>());
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return request;
            }, ct).ConfigureAwait(false);
            await EnsureSuccessAsync(response, "initiate multipart upload", key).ConfigureAwait(false);
            var xml = XDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            return Element(xml.Root, "UploadId")?.Value
                   ?? throw new IOException($"S3 returned no UploadId for '{key}'.");
        }

        private async Task<string> UploadPartAsync(string key, string uploadId, int partNumber, byte[] buffer, int count, CancellationToken ct)
        {
            string hash = Sha256Hex(buffer, 0, count);
            var query = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["partNumber"] = partNumber.ToString(CultureInfo.InvariantCulture),
                ["uploadId"] = uploadId
            };
            using var response = await SendAsync(() =>
            {
                var request = BuildRequest(HttpMethod.Put, key, query, hash);
                request.Content = new ByteArrayContent(buffer, 0, count);
                return request;
            }, ct).ConfigureAwait(false);
            await EnsureSuccessAsync(response, $"upload part {partNumber}", key).ConfigureAwait(false);
            var etag = response.Headers.ETag?.Tag
                       ?? (response.Headers.TryGetValues("ETag", out var values) ? values.FirstOrDefault() : null);
            return etag ?? throw new IOException($"S3 returned no ETag for part {partNumber} of '{key}'.");
        }

        private async Task CompleteMultipartAsync(string key, string uploadId, List<string> etags, CancellationToken ct)
        {
            var body = new StringBuilder("<CompleteMultipartUpload>");
            for (int i = 0; i < etags.Count; i++)
            {
                body.Append("<Part><PartNumber>").Append(i + 1).Append("</PartNumber><ETag>")
                    .Append(System.Security.SecurityElement.Escape(etags[i])).Append("</ETag></Part>");
            }
            body.Append("</CompleteMultipartUpload>");
            var bytes = Encoding.UTF8.GetBytes(body.ToString());
            string hash = Sha256Hex(bytes, 0, bytes.Length);
            var query = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["uploadId"] = uploadId };

            using var response = await SendAsync(() =>
            {
                var request = BuildRequest(HttpMethod.Post, key, query, hash);
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
                return request;
            }, ct).ConfigureAwait(false);
            await EnsureSuccessAsync(response, "complete multipart upload", key).ConfigureAwait(false);
            // S3 can answer 200 and still report an error in the body.
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (text.IndexOf("<Error>", StringComparison.Ordinal) >= 0)
                throw new IOException($"S3 could not complete the upload of '{key}': {Truncate(text)}");
        }

        private async Task AbortMultipartAsync(string key, string uploadId)
        {
            var query = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["uploadId"] = uploadId };
            using var response = await SendAsync(() => BuildRequest(HttpMethod.Delete, key, query, EmptySha256),
                CancellationToken.None).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- download

        public async Task DownloadAsync(string key, Stream destination, long offset = 0, long? length = null,
            CancellationToken cancellationToken = default)
        {
            FileStoreKey.Validate(key);
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (length == 0) return;

            var info = await GetInfoAsync(key, cancellationToken).ConfigureAwait(false)
                       ?? throw new FileNotFoundException($"No file in the store has key '{key}'.", key);
            long end = length.HasValue ? Math.Min(info.Size, offset + length.Value) : info.Size; // exclusive
            long position = offset;
            var buffer = new byte[81920];

            while (position < end)
            {
                long chunkEnd = Math.Min(end, position + _options.DownloadChunkBytes); // exclusive
                // One chunk, retried from wherever the previous attempt stopped.
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        long from = position;
                        using var response = await SendOnceAsync(() =>
                        {
                            var request = BuildRequest(HttpMethod.Get, key, null, EmptySha256);
                            request.Headers.Range = new RangeHeaderValue(from, chunkEnd - 1);
                            return request;
                        }, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                        if (response.StatusCode == HttpStatusCode.NotFound)
                            throw new FileNotFoundException($"No file in the store has key '{key}'.", key);
                        await EnsureSuccessAsync(response, "GET", key).ConfigureAwait(false);

                        using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                        int read;
                        while (position < chunkEnd
                               && (read = await body.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, chunkEnd - position), cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            await destination.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                            position += read;
                        }
                        if (position < chunkEnd)
                            throw new IOException($"The download of '{key}' ended early at byte {position}.");
                        break;
                    }
                    catch (Exception ex) when (attempt < _options.MaxAttempts && IsTransient(ex, cancellationToken))
                    {
                        await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                    }
                }
            }
        }

        // ---------------------------------------------------------------- metadata

        public async Task<FileStoreItem?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
        {
            FileStoreKey.Validate(key);
            using var response = await SendAsync(() => BuildRequest(HttpMethod.Head, key, null, EmptySha256),
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            await EnsureSuccessAsync(response, "HEAD", key).ConfigureAwait(false);
            long size = response.Content.Headers.ContentLength ?? 0;
            var modified = response.Content.Headers.LastModified?.UtcDateTime ?? DateTime.UtcNow;
            return new FileStoreItem(key, size, modified);
        }

        public async Task<IReadOnlyList<FileStoreItem>> ListAsync(string prefix, CancellationToken cancellationToken = default)
        {
            prefix = FileStoreKey.ValidatePrefix(prefix);
            var items = new List<FileStoreItem>();
            string? continuation = null;
            do
            {
                var query = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["list-type"] = "2" };
                if (prefix.Length > 0) query["prefix"] = prefix + "/";
                if (continuation != null) query["continuation-token"] = continuation;

                using var response = await SendAsync(() => BuildRequest(HttpMethod.Get, null, query, EmptySha256),
                    cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound) return items;
                await EnsureSuccessAsync(response, "list", prefix).ConfigureAwait(false);
                var xml = XDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                foreach (var contents in xml.Root!.Elements().Where(e => e.Name.LocalName == "Contents"))
                {
                    var k = Element(contents, "Key")?.Value;
                    if (string.IsNullOrEmpty(k) || k!.EndsWith("/", StringComparison.Ordinal)) continue;
                    long size = long.TryParse(Element(contents, "Size")?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
                    var modified = DateTime.TryParse(Element(contents, "LastModified")?.Value, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var m) ? m : DateTime.UtcNow;
                    items.Add(new FileStoreItem(k, size, modified));
                }
                bool truncated = string.Equals(Element(xml.Root, "IsTruncated")?.Value, "true", StringComparison.OrdinalIgnoreCase);
                continuation = truncated ? Element(xml.Root, "NextContinuationToken")?.Value : null;
            } while (continuation != null);
            return items;
        }

        public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            FileStoreKey.Validate(key);
            using var response = await SendAsync(() => BuildRequest(HttpMethod.Delete, key, null, EmptySha256),
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return;
            await EnsureSuccessAsync(response, "DELETE", key).ConfigureAwait(false);
        }

        public async Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken = default)
        {
            foreach (var item in await ListAsync(prefix, cancellationToken).ConfigureAwait(false))
                await DeleteAsync(item.Key, cancellationToken).ConfigureAwait(false);
        }

        // ---------------------------------------------------------------- bucket

        private async Task EnsureBucketAsync(CancellationToken ct)
        {
            if (_bucketEnsured || !_options.CreateBucket) return;
            await _bucketLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_bucketEnsured) return;
                using (var head = await SendAsync(() => BuildRequest(HttpMethod.Head, null, null, EmptySha256), ct).ConfigureAwait(false))
                {
                    if (head.StatusCode == HttpStatusCode.NotFound)
                    {
                        byte[] body = Array.Empty<byte>();
                        if (!string.Equals(_options.Region, "us-east-1", StringComparison.OrdinalIgnoreCase))
                        {
                            body = Encoding.UTF8.GetBytes(
                                "<CreateBucketConfiguration xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><LocationConstraint>"
                                + System.Security.SecurityElement.Escape(_options.Region) + "</LocationConstraint></CreateBucketConfiguration>");
                        }
                        string hash = body.Length == 0 ? EmptySha256 : Sha256Hex(body, 0, body.Length);
                        using var create = await SendAsync(() =>
                        {
                            var request = BuildRequest(HttpMethod.Put, null, null, hash);
                            request.Content = new ByteArrayContent(body);
                            return request;
                        }, ct).ConfigureAwait(false);
                        // Another process may have created it first.
                        if (create.StatusCode != HttpStatusCode.Conflict)
                            await EnsureSuccessAsync(create, "create bucket", _options.Bucket).ConfigureAwait(false);
                    }
                    else if (head.StatusCode != HttpStatusCode.Forbidden)
                    {
                        // Forbidden: the credentials may write objects without being allowed to
                        // inspect the bucket; let the object request report a real problem.
                        await EnsureSuccessAsync(head, "HEAD bucket", _options.Bucket).ConfigureAwait(false);
                    }
                }
                _bucketEnsured = true;
            }
            finally
            {
                _bucketLock.Release();
            }
        }

        // ---------------------------------------------------------------- transport

        private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct)
        {
            for (int attempt = 1; ; attempt++)
            {
                HttpResponseMessage? response = null;
                try
                {
                    response = await SendOnceAsync(build, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                    if (attempt < _options.MaxAttempts && IsRetryableStatus(response.StatusCode))
                    {
                        response.Dispose();
                        await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
                        continue;
                    }
                    return response;
                }
                catch (Exception ex) when (attempt < _options.MaxAttempts && IsTransient(ex, ct))
                {
                    response?.Dispose();
                    await Task.Delay(Backoff(attempt), ct).ConfigureAwait(false);
                }
            }
        }

        private async Task<HttpResponseMessage> SendOnceAsync(Func<HttpRequestMessage> build, HttpCompletionOption completion, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.RequestTimeout);
            using var request = build();
            try
            {
                return await _http.SendAsync(request, completion, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"S3 {request.Method} {request.RequestUri} timed out after {_options.RequestTimeout}.");
            }
        }

        private static bool IsRetryableStatus(HttpStatusCode status) =>
            (int)status >= 500 || (int)status == 429;

        private static bool IsTransient(Exception ex, CancellationToken ct) =>
            !ct.IsCancellationRequested && (ex is HttpRequestException || ex is IOException && ex is not FileNotFoundException || ex is TimeoutException);

        private static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt - 1));

        private static async Task EnsureSuccessAsync(HttpResponseMessage response, string operation, string key)
        {
            if (response.IsSuccessStatusCode) return;
            string body = response.Content == null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new IOException($"S3 {operation} '{key}' failed with {(int)response.StatusCode} {response.ReasonPhrase}: {Truncate(body)}");
        }

        private static string Truncate(string s) => s.Length > 500 ? s.Substring(0, 500) + "…" : s;

        private static XElement? Element(XElement? parent, string localName) =>
            parent?.Elements().FirstOrDefault(e => e.Name.LocalName == localName);

        // ---------------------------------------------------------------- SigV4

        private HttpRequestMessage BuildRequest(HttpMethod method, string? key, SortedDictionary<string, string>? query, string payloadHash)
        {
            var now = DateTime.UtcNow;
            string amzDate = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            string date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

            string host = _options.PathStyle ? _options.Endpoint : _options.Bucket + "." + _options.Endpoint;
            string path = _options.PathStyle ? "/" + Uri.EscapeDataString(_options.Bucket) : "";
            if (key != null) path += "/" + string.Join("/", key.Split('/').Select(Uri.EscapeDataString));
            if (path.Length == 0) path = "/";

            string canonicalQuery = query == null
                ? ""
                : string.Join("&", query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));

            string canonicalHeaders = "host:" + host + "\n"
                                      + "x-amz-content-sha256:" + payloadHash + "\n"
                                      + "x-amz-date:" + amzDate + "\n";
            const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
            string canonicalRequest = string.Join("\n", method.Method, path, canonicalQuery, canonicalHeaders, signedHeaders, payloadHash);

            string scope = date + "/" + _options.Region + "/s3/aws4_request";
            var canonicalBytes = Encoding.UTF8.GetBytes(canonicalRequest);
            string stringToSign = "AWS4-HMAC-SHA256\n" + amzDate + "\n" + scope + "\n" + Sha256Hex(canonicalBytes, 0, canonicalBytes.Length);

            byte[] signingKey = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + _options.SecretKey), date), _options.Region), "s3"), "aws4_request");
            string signature = Hex(Hmac(signingKey, stringToSign));

            var uri = new Uri((_options.Secure ? "https://" : "http://") + host + path + (canonicalQuery.Length > 0 ? "?" + canonicalQuery : ""));
            var request = new HttpRequestMessage(method, uri);
            request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
            request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
            request.Headers.TryAddWithoutValidation("Authorization",
                "AWS4-HMAC-SHA256 Credential=" + _options.AccessKey + "/" + scope + ",SignedHeaders=" + signedHeaders + ",Signature=" + signature);
            return request;
        }

        private static byte[] Hmac(byte[] key, string data)
        {
            using var hmac = new HMACSHA256(key);
            return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
        }

        private static string Sha256Hex(byte[] data, int offset, int count)
        {
            using var sha = SHA256.Create();
            return Hex(sha.ComputeHash(data, offset, count));
        }

        private static string Hex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public void Dispose()
        {
            _http.Dispose();
            _bucketLock.Dispose();
        }
    }
}
