using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.Common.V2;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Majorsilence.CrystalCmd.Client
{
    /// <summary>A table to upload: a DataTable, a data reader, objects, or an Arrow stream.</summary>
    public sealed class TableData
    {
        private readonly Func<IDataReader> _open;

        private TableData(Func<IDataReader> open) { _open = open; }

        internal IDataReader Open() => _open();

        public static TableData From(DataTable table)
        {
            if (table == null) throw new ArgumentNullException(nameof(table));
            return new TableData(table.CreateDataReader);
        }

        /// <summary>
        /// Rows straight from a reader, such as a database query: they stream to the server a
        /// segment at a time and are never all in memory. The reader is read once and disposed.
        /// </summary>
        public static TableData From(IDataReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            return new TableData(() => reader);
        }

        /// <summary>Objects, one row each, a column for each public property.</summary>
        public static TableData From<T>(IEnumerable<T> items)
        {
            if (items == null) throw new ArgumentNullException(nameof(items));
            return new TableData(() => new ObjectReader<T>(items));
        }

        /// <summary>An Apache Arrow IPC stream from another producer (pyarrow, a file). Re-segmented as it is read.</summary>
        public static TableData FromArrowStream(Stream arrowStream)
        {
            if (arrowStream == null) throw new ArgumentNullException(nameof(arrowStream));
            return new TableData(() => new ArrowDataReader(arrowStream, leaveOpen: true));
        }

        // Objects through the writer's own reader, which knows nullable properties.
        private sealed class ObjectReader<T> : IDataReader
        {
            private readonly DataTable _schema;
            private readonly IEnumerator<T> _items;
            private readonly System.Reflection.PropertyInfo[] _properties;
            private T _current;

            public ObjectReader(IEnumerable<T> items)
            {
                _items = items.GetEnumerator();
                _properties = Array.FindAll(typeof(T).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance),
                    p => p.CanRead && p.GetIndexParameters().Length == 0);
                _schema = null;
            }

            public int FieldCount => _properties.Length;
            public string GetName(int i) => _properties[i].Name;
            public Type GetFieldType(int i) => Nullable.GetUnderlyingType(_properties[i].PropertyType) ?? _properties[i].PropertyType;
            public object GetValue(int i) => _properties[i].GetValue(_current, null) ?? DBNull.Value;
            public int GetValues(object[] values)
            {
                int n = Math.Min(values.Length, FieldCount);
                for (int i = 0; i < n; i++) values[i] = GetValue(i);
                return n;
            }
            public bool Read()
            {
                if (!_items.MoveNext()) return false;
                _current = _items.Current;
                return true;
            }
            public void Dispose() => _items.Dispose();
            public void Close() => Dispose();
            public object this[int i] => GetValue(i);
            public object this[string name] => GetValue(GetOrdinal(name));
            public int GetOrdinal(string name) => Array.FindIndex(_properties, p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            public bool IsDBNull(int i) => GetValue(i) is DBNull;
            public string GetDataTypeName(int i) => GetFieldType(i).Name;
            public bool GetBoolean(int i) => (bool)GetValue(i);
            public byte GetByte(int i) => (byte)GetValue(i);
            public long GetBytes(int i, long fieldOffset, byte[] buffer, int bufferoffset, int length) => throw new NotSupportedException();
            public char GetChar(int i) => (char)GetValue(i);
            public long GetChars(int i, long fieldoffset, char[] buffer, int bufferoffset, int length) => throw new NotSupportedException();
            public IDataReader GetData(int i) => throw new NotSupportedException();
            public DateTime GetDateTime(int i) => (DateTime)GetValue(i);
            public decimal GetDecimal(int i) => (decimal)GetValue(i);
            public double GetDouble(int i) => (double)GetValue(i);
            public float GetFloat(int i) => (float)GetValue(i);
            public Guid GetGuid(int i) => (Guid)GetValue(i);
            public short GetInt16(int i) => (short)GetValue(i);
            public int GetInt32(int i) => (int)GetValue(i);
            public long GetInt64(int i) => (long)GetValue(i);
            public string GetString(int i) => (string)GetValue(i);
            public DataTable GetSchemaTable() => _schema;
            public bool NextResult() => false;
            public int Depth => 0;
            public bool IsClosed => false;
            public int RecordsAffected => -1;
        }
    }

    /// <summary>The tables of a report, for <see cref="ReportV2Client.ExportAsync"/>.</summary>
    public sealed class ReportTables : IEnumerable<ReportTables.Entry>
    {
        private readonly List<Entry> _entries = new List<Entry>();

        public sealed class Entry
        {
            internal Entry(string subReportName, string tableName, TableData data)
            {
                SubReportName = subReportName;
                TableName = tableName;
                Data = data;
            }

            public string SubReportName { get; }
            public string TableName { get; }
            public TableData Data { get; }
        }

        /// <summary>
        /// A main report table, by its name in the template or its index there, counted from 0.
        /// The RptEngine worker counts from 1 when no table of the report is sent as 0; the main
        /// report and each subreport are looked at separately.
        /// </summary>
        public ReportTables Add(string tableName, TableData data)
        {
            _entries.Add(new Entry(null, tableName, data));
            return this;
        }

        /// <summary>A subreport's table, named or numbered as in <see cref="Add"/>.</summary>
        public ReportTables AddSubReport(string subReportName, string tableName, TableData data)
        {
            _entries.Add(new Entry(subReportName, tableName, data));
            return this;
        }

        public IEnumerator<Entry> GetEnumerator() => _entries.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>What uploading one table did.</summary>
    public sealed class TableUploadResult
    {
        public long Rows { get; internal set; }
        public int Segments { get; internal set; }
        public long Bytes { get; internal set; }
    }

    public sealed class ReportV2ClientOptions
    {
        /// <summary>Each table is uploaded in segments of about this size, each retried on its own.</summary>
        public long SegmentBytes { get; set; } = 256L * 1024 * 1024;

        /// <summary>Where segments are written before upload; two at most exist at once per table.</summary>
        public string SpoolDirectory { get; set; } = Path.GetTempPath();

        public ArrowWriteOptions Arrow { get; set; } = new ArrowWriteOptions();

        /// <summary>Attempts per segment upload or download before a transient failure is given up on.</summary>
        public int MaxAttempts { get; set; } = 4;

        /// <summary>Time allowed for one request (one segment upload, one download).</summary>
        public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromHours(1);

        public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>How long <see cref="ReportV2Client.WaitForCompletionAsync"/> waits.</summary>
        public TimeSpan MaxWait { get; set; } = TimeSpan.FromHours(6);
    }

    /// <summary>
    /// The client for <c>/v2/reports</c>: tables of any size, uploaded as Apache Arrow
    /// segments, never held whole in memory on either side.
    /// </summary>
    /// <example>
    /// <code lang="cs">
    /// using var client = new ReportV2Client("https://crystalcmd.example.com", bearerToken);
    /// using var template = File.OpenRead("orders.rpt");
    /// using var output = File.Create("orders.pdf");
    /// using var orders = command.ExecuteReader();   // streams; never all in memory
    /// await client.ExportAsync(template, new ReportRequestV2 { ExportAs = ExportTypes.PDF },
    ///     new ReportTables().Add("Orders", TableData.From(orders)), output);
    /// </code>
    /// </example>
    public sealed class ReportV2Client : IDisposable
    {
        private readonly HttpClient _http;
        private readonly bool _ownsClient;
        private readonly ReportV2ClientOptions _options;

        public ReportV2Client(string serverUrl, string bearerToken, ReportV2ClientOptions options = null)
            : this(CreateClient(serverUrl, string.IsNullOrEmpty(bearerToken) ? null : new AuthenticationHeaderValue("Bearer", bearerToken)), options, ownsClient: true)
        {
        }

        public static ReportV2Client WithBasicAuth(string serverUrl, string username, string password, ReportV2ClientOptions options = null) =>
            new ReportV2Client(CreateClient(serverUrl, new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + password)))), options, ownsClient: true);

        /// <summary>
        /// On a client the caller configured: <see cref="HttpClient.BaseAddress"/> set,
        /// authentication in its default headers, and a <see cref="HttpClient.Timeout"/> long
        /// enough for one segment (or infinite; <see cref="ReportV2ClientOptions.RequestTimeout"/>
        /// bounds each request). Not disposed with this one.
        /// </summary>
        public ReportV2Client(HttpClient httpClient, ReportV2ClientOptions options = null)
            : this(httpClient, options, ownsClient: false)
        {
        }

        private ReportV2Client(HttpClient httpClient, ReportV2ClientOptions options, bool ownsClient)
        {
            _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            if (_http.BaseAddress == null) throw new ArgumentException("The HttpClient needs a BaseAddress.", nameof(httpClient));
            _options = options ?? new ReportV2ClientOptions();
            _ownsClient = ownsClient;
        }

        private static HttpClient CreateClient(string serverUrl, AuthenticationHeaderValue auth)
        {
            var handler = new HttpClientHandler { CookieContainer = new CookieContainer() };
            var client = new HttpClient(handler) { BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/"), Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            if (auth != null) client.DefaultRequestHeaders.Authorization = auth;
            return client;
        }

        private static string Path(string reportId, string rest = "") =>
            ReportsV2Api.RoutePrefix + (reportId == null ? "" : "/" + Uri.EscapeDataString(reportId)) + rest;

        // ------------------------------------------------------------ steps

        /// <summary>Creates the report from its template and options; the status's Id is its handle.</summary>
        public async Task<ReportStatusV2> CreateAsync(Stream template, ReportRequestV2 request, CancellationToken cancellationToken = default)
        {
            if (template == null) throw new ArgumentNullException(nameof(template));
            using (var content = new MultipartFormDataContent())
            {
                var json = new StringContent(JsonConvert.SerializeObject(request ?? new ReportRequestV2()), Encoding.UTF8, "application/json");
                content.Add(json, ReportsV2Api.RequestPartName);
                var rpt = new StreamContent(template);
                rpt.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                content.Add(rpt, ReportsV2Api.TemplatePartName, "template.rpt");
                using (var response = await SendOnce(() => new HttpRequestMessage(HttpMethod.Post, Path(null)) { Content = content }, cancellationToken).ConfigureAwait(false))
                    return await ReadStatus(response).ConfigureAwait(false);
            }
        }

        public Task<TableUploadResult> UploadTableAsync(string reportId, string tableName, TableData data, CancellationToken cancellationToken = default) =>
            Upload(reportId, null, tableName, data, cancellationToken);

        public Task<TableUploadResult> UploadSubReportTableAsync(string reportId, string subReportName, string tableName, TableData data,
            CancellationToken cancellationToken = default) =>
            Upload(reportId, subReportName ?? throw new ArgumentNullException(nameof(subReportName)), tableName, data, cancellationToken);

        public async Task<ReportStatusV2> SubmitAsync(string reportId, CancellationToken cancellationToken = default)
        {
            using (var response = await Send(() => new HttpRequestMessage(HttpMethod.Post, Path(reportId, "/submit")), cancellationToken).ConfigureAwait(false))
                return await ReadStatus(response).ConfigureAwait(false);
        }

        public async Task<ReportStatusV2> GetStatusAsync(string reportId, CancellationToken cancellationToken = default)
        {
            using (var response = await Send(() => new HttpRequestMessage(HttpMethod.Get, Path(reportId)), cancellationToken).ConfigureAwait(false))
                return await ReadStatus(response).ConfigureAwait(false);
        }

        /// <summary>Polls until the report is rendered; throws when it failed or expired.</summary>
        public async Task<ReportStatusV2> WaitForCompletionAsync(string reportId, CancellationToken cancellationToken = default)
        {
            var deadline = DateTime.UtcNow + _options.MaxWait;
            while (true)
            {
                var status = await GetStatusAsync(reportId, cancellationToken).ConfigureAwait(false);
                switch (status.Status)
                {
                    case ReportStateV2.Completed:
                        return status;
                    case ReportStateV2.Failed:
                        throw new CrystalCmdException($"Report {reportId} failed: {status.Error}");
                    case ReportStateV2.Expired:
                        throw new CrystalCmdException($"Report {reportId} expired before it was rendered.");
                    case ReportStateV2.Uploading:
                        throw new CrystalCmdException($"Report {reportId} has not been submitted.");
                }
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"Report {reportId} was still {status.Status} after {_options.MaxWait}.");
                await Task.Delay(_options.PollInterval, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Copies the rendered output into <paramref name="destination"/>, resuming after a dropped connection.</summary>
        public async Task DownloadAsync(string reportId, Stream destination, CancellationToken cancellationToken = default)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            long written = 0;
            long? total = null;
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using (var timeout = Timeout(cancellationToken))
                    using (var request = new HttpRequestMessage(HttpMethod.Get, Path(reportId, "/output")))
                    {
                        if (written > 0) request.Headers.Range = new RangeHeaderValue(written, null);
                        using (var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false))
                        {
                            await EnsureSuccess(response).ConfigureAwait(false);
                            if (written > 0 && response.StatusCode != HttpStatusCode.PartialContent)
                                throw new CrystalCmdException("The server did not resume the download from where it stopped.");
                            if (total == null)
                                total = response.Content.Headers.ContentLength;
                            using (var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            {
                                var buffer = new byte[81920];
                                int read;
                                while ((read = await body.ReadAsync(buffer, 0, buffer.Length, timeout.Token).ConfigureAwait(false)) > 0)
                                {
                                    await destination.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                                    written += read;
                                }
                            }
                        }
                    }
                    if (total.HasValue && written < total.Value)
                        throw new IOException($"The download ended at {written} of {total} bytes.");
                    return;
                }
                catch (Exception ex) when (attempt < _options.MaxAttempts && IsTransient(ex, cancellationToken))
                {
                    await Task.Delay(Backoff(attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        public async Task DeleteAsync(string reportId, CancellationToken cancellationToken = default)
        {
            using (var response = await Send(() => new HttpRequestMessage(HttpMethod.Delete, Path(reportId)), cancellationToken).ConfigureAwait(false))
            {
                if (response.StatusCode != HttpStatusCode.NotFound)
                    await EnsureSuccess(response).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// All of it: create the report, upload every table, submit, wait, download the output
        /// into <paramref name="destination"/>, and delete the report from the server.
        /// </summary>
        public async Task<ReportStatusV2> ExportAsync(Stream template, ReportRequestV2 request, ReportTables tables, Stream destination,
            CancellationToken cancellationToken = default)
        {
            var created = await CreateAsync(template, request, cancellationToken).ConfigureAwait(false);
            string id = created.Id;
            try
            {
                foreach (var table in tables ?? new ReportTables())
                    await Upload(id, table.SubReportName, table.TableName, table.Data, cancellationToken).ConfigureAwait(false);
                await SubmitAsync(id, cancellationToken).ConfigureAwait(false);
                var done = await WaitForCompletionAsync(id, cancellationToken).ConfigureAwait(false);
                await DownloadAsync(id, destination, cancellationToken).ConfigureAwait(false);
                return done;
            }
            finally
            {
                try { await DeleteAsync(id, CancellationToken.None).ConfigureAwait(false); }
                catch { /* the server removes it at expiry */ }
            }
        }

        // ------------------------------------------------------------ uploads

        private async Task<TableUploadResult> Upload(string reportId, string subReportName, string tableName, TableData data, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(reportId)) throw new ArgumentNullException(nameof(reportId));
            if (string.IsNullOrEmpty(tableName)) throw new ArgumentNullException(nameof(tableName));
            if (data == null) throw new ArgumentNullException(nameof(data));

            string tablePath = (subReportName == null ? "" : "/subreports/" + Uri.EscapeDataString(subReportName))
                               + "/tables/" + Uri.EscapeDataString(tableName);
            var result = new TableUploadResult();
            Directory.CreateDirectory(_options.SpoolDirectory);
            Task pending = null;
            var spooled = new List<string>();

            try
            {
                using (var reader = data.Open())
                {
                    result.Rows = await ArrowTableWriter.WriteSegmentsAsync(reader, _options.SegmentBytes,
                        openSegment: n =>
                        {
                            var file = System.IO.Path.Combine(_options.SpoolDirectory, "crystalcmd-" + Guid.NewGuid().ToString("N") + ".arrow");
                            lock (spooled) spooled.Add(file);
                            return new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1024 * 1024);
                        },
                        segmentWritten: async (n, stream) =>
                        {
                            // One upload in flight while the next segment is written.
                            if (pending != null) await pending.ConfigureAwait(false);
                            pending = UploadSegment(reportId, tablePath, n, (FileStream)stream, result, ct);
                        },
                        options: _options.Arrow, cancellationToken: ct).ConfigureAwait(false);
                }
                if (pending != null) await pending.ConfigureAwait(false);
                return result;
            }
            finally
            {
                lock (spooled)
                    foreach (var file in spooled)
                        try { File.Delete(file); } catch { }
            }
        }

        private async Task UploadSegment(string reportId, string tablePath, int segment, FileStream file, TableUploadResult result, CancellationToken ct)
        {
            using (file)
            {
                string path = Path(reportId, tablePath + "/segments/" + segment.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using (var response = await Send(() =>
                       {
                           file.Position = 0;
                           var content = new StreamContent(new NonDisposingStream(file), 1024 * 1024);
                           content.Headers.ContentType = new MediaTypeHeaderValue(ReportsV2Api.ArrowStreamMediaType);
                           content.Headers.ContentLength = file.Length;
                           return new HttpRequestMessage(HttpMethod.Put, path) { Content = content };
                       }, ct).ConfigureAwait(false))
                {
                    await EnsureSuccess(response).ConfigureAwait(false);
                }
                lock (result)
                {
                    result.Segments++;
                    result.Bytes += file.Length;
                }
            }
        }

        // ------------------------------------------------------------ transport

        private CancellationTokenSource Timeout(CancellationToken ct)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_options.RequestTimeout);
            return cts;
        }

        /// <summary>Sends, retrying transient failures (connection errors, 5xx, 408, 429) with a fresh request each time.</summary>
        private async Task<HttpResponseMessage> Send(Func<HttpRequestMessage> build, CancellationToken ct)
        {
            for (int attempt = 1; ; attempt++)
            {
                HttpResponseMessage response = null;
                try
                {
                    response = await SendOnce(build, ct).ConfigureAwait(false);
                    int code = (int)response.StatusCode;
                    if (attempt < _options.MaxAttempts && (code >= 500 || code == 408 || code == 429))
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

        private async Task<HttpResponseMessage> SendOnce(Func<HttpRequestMessage> build, CancellationToken ct)
        {
            using (var timeout = Timeout(ct))
            using (var request = build())
            {
                try
                {
                    return await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"{request.Method} {request.RequestUri} timed out after {_options.RequestTimeout}.");
                }
            }
        }

        private static bool IsTransient(Exception ex, CancellationToken ct) =>
            !ct.IsCancellationRequested && (ex is HttpRequestException || ex is IOException || ex is TimeoutException);

        private static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));

        private static async Task<ReportStatusV2> ReadStatus(HttpResponseMessage response)
        {
            await EnsureSuccess(response).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            return JsonConvert.DeserializeObject<ReportStatusV2>(json);
        }

        private static async Task EnsureSuccess(HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode) return;
            string body = response.Content == null ? "" : await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            string detail = body;
            try
            {
                var parsed = JObject.Parse(body);
                detail = (string)parsed["detail"] ?? (string)parsed["Error"] ?? body;
            }
            catch (JsonException)
            {
            }
            throw new CrystalCmdException($"The server answered {(int)response.StatusCode} {response.ReasonPhrase}: {detail}");
        }

        public void Dispose()
        {
            if (_ownsClient) _http.Dispose();
        }

        /// <summary>Lets a request's content be disposed without closing the spooled file, so a retry can reread it.</summary>
        private sealed class NonDisposingStream : Stream
        {
            private readonly Stream _inner;
            public NonDisposingStream(Stream inner) { _inner = inner; }
            public override bool CanRead => true;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => _inner.Position = value; }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                _inner.ReadAsync(buffer, offset, count, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
