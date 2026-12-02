using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.Common.V2;
using Majorsilence.CrystalCmd.Routing;
using Majorsilence.CrystalCmd.Storage;
using Majorsilence.CrystalCmd.WorkQueues;
using Majorsilence.CrystalCmd.WorkQueues.V2;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Majorsilence.CrystalCmd.Server.Controllers
{
    /// <summary>
    /// v2 reports: a resource built for data of any size. A report is created with its
    /// template and options, its tables are uploaded as Apache Arrow IPC stream segments (each
    /// streamed straight to the shared file store, and each retryable on its own), it is
    /// submitted, polled, and its output downloaded. No table passes through memory or the
    /// queue database.
    /// </summary>
    /// <remarks>
    /// <code>
    /// POST   /v2/reports                                                      multipart: request (JSON), template (.rpt)
    /// PUT    /v2/reports/{id}/tables/{table}/segments/{n}                     body: Arrow IPC stream
    /// PUT    /v2/reports/{id}/subreports/{subreport}/tables/{table}/segments/{n}
    /// DELETE /v2/reports/{id}/tables/{table}                                  (and the subreport form) start a table again
    /// POST   /v2/reports/{id}/submit
    /// GET    /v2/reports/{id}                                                 status
    /// GET    /v2/reports/{id}/output                                          the rendered file; Range is honoured
    /// DELETE /v2/reports/{id}
    /// </code>
    /// </remarks>
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme + ",Basic")]
    [Route(ReportsV2Api.RoutePrefix)]
    public class ReportsV2Controller : ControllerBase
    {
        internal const long DefaultMaxSegmentBytes = 8L * 1024 * 1024 * 1024;   // 8 GiB
        internal const long DefaultMaxReportBytes = 64L * 1024 * 1024 * 1024;   // 64 GiB
        private const int MaxRequestJsonBytes = 1024 * 1024;
        private const int MaxSchemaBytes = 16 * 1024 * 1024;

        private static readonly JsonSerializerSettings JsonOut = new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore,
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            Formatting = Formatting.Indented
        };

        private readonly ILogger<ReportsV2Controller> _logger;
        private readonly IConfiguration _configuration;
        private readonly IFileStore _store;

        public ReportsV2Controller(ILogger<ReportsV2Controller> logger, IConfiguration configuration, IFileStore store)
        {
            _logger = logger;
            _configuration = configuration;
            _store = store;
        }

        private long MaxSegmentBytes => _configuration.GetValue<long?>("Storage:MaxSegmentBytes") ?? DefaultMaxSegmentBytes;
        private long MaxReportBytes => _configuration.GetValue<long?>("Storage:MaxReportBytes") ?? DefaultMaxReportBytes;
        private WorkQueue Queue(string channel = QueueChannels.CrystalReports) => WorkQueue.CreateDefault(channel, _configuration);

        // ------------------------------------------------------------------ create

        // No parameters, on purpose: any parameter makes MVC build its value providers, and
        // the form one reads (and buffers) a multipart body before this action could stream it.
        [HttpPost]
        public async Task<IActionResult> Create()
        {
            var ct = HttpContext.RequestAborted;
            if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var contentType)
                || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
                return Problem(StatusCodes.Status415UnsupportedMediaType,
                    $"Send multipart/form-data with a '{ReportsV2Api.RequestPartName}' part (JSON) and a '{ReportsV2Api.TemplatePartName}' part (the .rpt).");
            var boundary = HeaderUtilities.RemoveQuotes(contentType.Boundary).Value;
            if (string.IsNullOrEmpty(boundary))
                return Problem(StatusCodes.Status400BadRequest, "The multipart body has no boundary.");

            string id = Guid.NewGuid().ToString("D");
            ReportRequestV2 request = new ReportRequestV2();
            bool haveTemplate = false;
            IActionResult refusal = null;
            try
            {
                var reader = new MultipartReader(boundary, Request.Body);
                MultipartSection section;
                while (refusal == null && (section = await reader.ReadNextSectionAsync(ct)) != null)
                {
                    var disposition = section.GetContentDispositionHeader();
                    string name = HeaderUtilities.RemoveQuotes(disposition?.Name ?? default).Value ?? "";
                    if (name.Equals(ReportsV2Api.RequestPartName, StringComparison.OrdinalIgnoreCase))
                    {
                        var json = await ReadLimitedString(section.Body, MaxRequestJsonBytes, ct);
                        if (json == null)
                        {
                            refusal = Problem(StatusCodes.Status413PayloadTooLarge, $"The '{ReportsV2Api.RequestPartName}' part is larger than {MaxRequestJsonBytes} bytes.");
                            continue;
                        }
                        try
                        {
                            request = JsonConvert.DeserializeObject<ReportRequestV2>(json) ?? new ReportRequestV2();
                        }
                        catch (JsonException ex)
                        {
                            refusal = Problem(StatusCodes.Status400BadRequest, $"The '{ReportsV2Api.RequestPartName}' part is not valid JSON: {ex.Message}");
                        }
                    }
                    else if (name.Equals(ReportsV2Api.TemplatePartName, StringComparison.OrdinalIgnoreCase))
                    {
                        await _store.UploadAsync(ReportStoreLayout.TemplateKey(id), section.Body, ct);
                        haveTemplate = true;
                    }
                }

                if (refusal == null && !haveTemplate)
                    refusal = Problem(StatusCodes.Status400BadRequest, $"The '{ReportsV2Api.TemplatePartName}' part (the .rpt) is missing.");
                if (refusal != null)
                {
                    await TryDeleteReport(id);
                    return refusal;
                }

                // Written last: a report exists once its request does.
                await ReportStoreLayout.WriteJsonAsync(_store, ReportStoreLayout.RequestKey(id), new StoredRequest
                {
                    Owner = PollTokenProtector.OwnerOf(User),
                    CreatedUtc = DateTime.UtcNow,
                    Request = request
                }, ct);
            }
            catch
            {
                await TryDeleteReport(id);
                throw;
            }

            var handle = PollTokenProtector.Protect(id, User, _configuration);
            _logger.LogInformation("v2 report {Id} created", id);
            var status = new ReportStatusV2 { Id = handle, Status = ReportStateV2.Uploading, CreatedUtc = DateTime.UtcNow };
            Response.Headers[HeaderNames.Location] = $"/{ReportsV2Api.RoutePrefix}/{Uri.EscapeDataString(handle)}";
            return Json(StatusCodes.Status201Created, status);
        }

        // ------------------------------------------------------------------ tables

        [HttpPut("{handle}/tables/{table}/segments/{segment:int}")]
        [DisableRequestSizeLimit]
        public Task<IActionResult> UploadTableSegment(string handle, string table, int segment, CancellationToken ct) =>
            UploadSegment(handle, null, table, segment, ct);

        [HttpPut("{handle}/subreports/{subreport}/tables/{table}/segments/{segment:int}")]
        [DisableRequestSizeLimit]
        public Task<IActionResult> UploadSubreportTableSegment(string handle, string subreport, string table, int segment, CancellationToken ct) =>
            UploadSegment(handle, subreport, table, segment, ct);

        [HttpDelete("{handle}/tables/{table}")]
        public Task<IActionResult> DeleteTable(string handle, string table, CancellationToken ct) =>
            DeleteTableCore(handle, null, table, ct);

        [HttpDelete("{handle}/subreports/{subreport}/tables/{table}")]
        public Task<IActionResult> DeleteSubreportTable(string handle, string subreport, string table, CancellationToken ct) =>
            DeleteTableCore(handle, subreport, table, ct);

        private async Task<IActionResult> UploadSegment(string handle, string subreport, string table, int segment, CancellationToken ct)
        {
            var (id, stored, refusal) = await Resolve(handle, ct);
            if (refusal != null) return refusal;
            try
            {
                ReportStoreLayout.CheckName(table, "table");
                if (subreport != null) ReportStoreLayout.CheckName(subreport, "subreport");
                ReportStoreLayout.SegmentKey(id, subreport, table, segment);
            }
            catch (ArgumentException ex)
            {
                return Problem(StatusCodes.Status400BadRequest, ex.Message);
            }
            if (await IsSubmitted(id, ct))
                return Problem(StatusCodes.Status409Conflict, "The report has been submitted; its tables can no longer change.");

            if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var contentType)
                || !contentType.MediaType.Equals(ReportsV2Api.ArrowStreamMediaType, StringComparison.OrdinalIgnoreCase))
                return Problem(StatusCodes.Status415UnsupportedMediaType, $"A table segment is sent as {ReportsV2Api.ArrowStreamMediaType}.");

            // The report's limit is enforced as segments arrive, not only at submit, so one
            // report cannot fill the store. A segment being replaced does not count twice.
            string key = ReportStoreLayout.SegmentKey(id, subreport, table, segment);
            long reportLimit = MaxReportBytes;
            long remaining = reportLimit - await StoredTableBytes(id, except: key, ct);
            long limit = Math.Max(0, Math.Min(MaxSegmentBytes, remaining));
            IActionResult TooLarge() => Problem(StatusCodes.Status413PayloadTooLarge,
                limit < MaxSegmentBytes
                    ? $"The report's tables can total at most {reportLimit} bytes; this segment does not fit in what is left."
                    : $"A segment can be at most {limit} bytes; split the table into more segments.");
            if (limit == 0 || Request.ContentLength > limit)
                return TooLarge();

            // Read the schema off the front of the stream before storing anything, so a body
            // that is not an Arrow stream, or has columns a report cannot bind, is refused now.
            byte[] head;
            Apache.Arrow.Schema schema;
            try
            {
                head = await ReadSchemaMessage(Request.Body, ct);
                schema = ArrowDataReader.ReadSchema(new MemoryStream(head));
                ArrowTypeMap.EnsureSupported(schema);
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is NotSupportedException || ex is EndOfStreamException
                                       || ex is ArgumentException || ex is IOException && !ct.IsCancellationRequested)
            {
                return Problem(StatusCodes.Status400BadRequest, ex.Message);
            }

            using (var body = new LimitedStream(new PrefixedStream(head, Request.Body), limit))
            {
                try
                {
                    await _store.UploadAsync(key, body, ct);
                }
                catch (PayloadTooLargeException)
                {
                    await DeleteSegment(key);
                    return TooLarge();
                }
            }

            // Uploads running side by side each saw the same room. Whichever finishes over the
            // report's limit is taken out again, so what stays stored is within it.
            if (await StoredTableBytes(id, except: null, ct) > reportLimit)
            {
                await DeleteSegment(key);
                return Problem(StatusCodes.Status413PayloadTooLarge,
                    $"The report's tables can total at most {reportLimit} bytes; this segment does not fit in what is left.");
            }

            var info = await _store.GetInfoAsync(key, ct);
            var columns = schema.FieldsList.Select(f => new ColumnInfoV2 { Name = f.Name, Type = ArrowTypeMap.FromArrow(f.DataType)!.FullName }).ToList();
            await ReportStoreLayout.WriteJsonAsync(_store, key + ".json", columns, ct);

            _logger.LogInformation("v2 report {Id}: segment {Segment} of {Table} stored ({Bytes} bytes)", id, segment,
                ForLog(subreport == null ? table : subreport + "/" + table), info?.Size);
            return Json(StatusCodes.Status201Created, new TableInfoV2
            {
                TableName = table,
                SubReportName = subreport,
                Bytes = info?.Size ?? 0,
                Columns = columns
            });
        }

        private async Task<IActionResult> DeleteTableCore(string handle, string subreport, string table, CancellationToken ct)
        {
            var (id, _, refusal) = await Resolve(handle, ct);
            if (refusal != null) return refusal;
            if (await IsSubmitted(id, ct))
                return Problem(StatusCodes.Status409Conflict, "The report has been submitted; its tables can no longer change.");
            string first;
            try
            {
                first = ReportStoreLayout.SegmentKey(id, subreport, ReportStoreLayout.CheckName(table, "table"), 0);
            }
            catch (ArgumentException ex)
            {
                return Problem(StatusCodes.Status400BadRequest, ex.Message);
            }
            await _store.DeletePrefixAsync(first.Substring(0, first.LastIndexOf('/')), ct);
            return NoContent();
        }

        // ------------------------------------------------------------------ submit

        [HttpPost("{handle}/submit")]
        public async Task<IActionResult> Submit(string handle, CancellationToken ct)
        {
            var (id, stored, refusal) = await Resolve(handle, ct);
            if (refusal != null) return refusal;
            if (await IsSubmitted(id, ct))
                return Problem(StatusCodes.Status409Conflict, "The report has already been submitted.");

            var tables = await ListTables(id, ct);
            var problems = new List<string>();
            foreach (var t in tables)
            {
                var missing = Enumerable.Range(0, t.Segments.Count).Except(t.Segments.Select(s => s.Number)).ToList();
                if (missing.Count > 0)
                    problems.Add($"table {Label(t)} is missing segment(s) {string.Join(", ", missing.Take(10))}: segments are numbered from 0 with none skipped");
                var shapes = t.Segments.Select(s => string.Join("|", s.Columns.Select(c => c.Name + ":" + c.Type))).Distinct().ToList();
                if (shapes.Count > 1)
                    problems.Add($"table {Label(t)} has segments with different columns; every segment must have the same columns");
            }
            if (problems.Count > 0)
                return Problem(StatusCodes.Status400BadRequest, "The tables cannot be submitted: " + string.Join("; ", problems) + ".");
            long total = tables.Sum(t => t.Segments.Sum(s => s.Bytes));
            if (total > MaxReportBytes)
                return Problem(StatusCodes.Status413PayloadTooLarge, $"The report's tables total {total} bytes; at most {MaxReportBytes} are accepted.");

            var data = stored.Request.ToData();
            byte[] template;
            using (var ms = new MemoryStream())
            {
                await _store.DownloadAsync(ReportStoreLayout.TemplateKey(id), ms, 0, null, ct);
                template = ms.ToArray();
            }

            RoutingDecision route;
            try
            {
                var defaultBackend = BackendRouter.ParseDefault(_configuration[BackendRouter.DefaultBackendSetting]);
                route = BackendRouter.Route(data, template, defaultBackend, tables.Select(t => (t.SubReportName, t.TableName)));
                _logger.LogInformation("v2 report {Id} routed to {Backend}: {Reason}", id, route.Backend, ForLog(route.Reason));
            }
            catch (BackendRefusedException ex)
            {
                return Problem(StatusCodes.Status400BadRequest, ex.Message);
            }

            var item = new QueueItem
            {
                Id = id,
                Data = data,
                Stored = new StoredReport
                {
                    TemplateKey = ReportStoreLayout.TemplateKey(id),
                    Tables = tables.Select(t => new StoredTable
                    {
                        TableName = t.TableName,
                        SubReportName = t.SubReportName,
                        SegmentKeys = t.Segments.OrderBy(s => s.Number).Select(s => s.Key).ToList()
                    }).ToList()
                }
            };
            try
            {
                // The queue's primary key makes this the one submit that wins.
                await Queue(route.ReportsChannel).Enqueue(item);
            }
            catch (DbException ex)
            {
                _logger.LogInformation("v2 report {Id}: a second submit lost the race: {Message}", id, ForLog(ex.Message));
                return Problem(StatusCodes.Status409Conflict, "The report has already been submitted.");
            }
            RenderMetrics.RecordRouted(route.Backend, RenderMetrics.ExportKind);

            var manifest = new StoredManifest
            {
                SubmittedUtc = DateTime.UtcNow,
                Backend = route.Backend.ToString(),
                BackendReason = route.Reason,
                Tables = tables.Select(ToInfo).ToList()
            };
            await ReportStoreLayout.WriteJsonAsync(_store, ReportStoreLayout.ManifestKey(id), manifest, ct);
            Routing.AddResponseHeaders(Response, route);

            var status = await BuildStatus(handle, id, stored, ct);
            Response.Headers[HeaderNames.Location] = $"/{ReportsV2Api.RoutePrefix}/{Uri.EscapeDataString(handle)}";
            return Json(StatusCodes.Status202Accepted, status);
        }

        // ------------------------------------------------------------------ status & output

        [HttpGet("{handle}")]
        public async Task<IActionResult> Status(string handle, CancellationToken ct)
        {
            var (id, stored, refusal) = await Resolve(handle, ct);
            if (refusal != null) return refusal;
            return Json(StatusCodes.Status200OK, await BuildStatus(handle, id, stored, ct));
        }

        [HttpGet("{handle}/output")]
        public async Task<IActionResult> Output(string handle, CancellationToken ct)
        {
            var (id, stored, refusal) = await Resolve(handle, ct);
            if (refusal != null) return refusal;

            var result = await ReportStoreLayout.ReadJsonAsync<StoredResult>(_store, ReportStoreLayout.ResultKey(id), ct);
            if (result == null)
            {
                var status = await BuildStatus(handle, id, stored, ct);
                return Json(StatusCodes.Status409Conflict, status);
            }

            string key = ReportStoreLayout.OutputKey(id, result.FileName);
            var info = await _store.GetInfoAsync(key, ct);
            if (info == null) return Problem(StatusCodes.Status404NotFound, "The report's output is no longer kept.");

            long size = info.Size, offset = 0, length = size;
            Response.Headers[HeaderNames.AcceptRanges] = "bytes";
            var range = Request.GetTypedHeaders().Range;
            if (range != null && range.Ranges.Count == 1 && string.Equals(range.Unit.Value, "bytes", StringComparison.OrdinalIgnoreCase))
            {
                var r = range.Ranges.First();
                if (r.From.HasValue)
                {
                    offset = r.From.Value;
                    long end = r.To.HasValue ? Math.Min(r.To.Value, size - 1) : size - 1;
                    length = end - offset + 1;
                }
                else if (r.To.HasValue)
                {
                    length = Math.Min(r.To.Value, size);
                    offset = size - length;
                }
                if (offset >= size || length <= 0)
                {
                    Response.Headers[HeaderNames.ContentRange] = $"bytes */{size}";
                    return StatusCode(StatusCodes.Status416RangeNotSatisfiable);
                }
                Response.StatusCode = StatusCodes.Status206PartialContent;
                Response.Headers[HeaderNames.ContentRange] = $"bytes {offset}-{offset + length - 1}/{size}";
            }
            else
            {
                Response.StatusCode = StatusCodes.Status200OK;
            }

            Response.ContentType = result.MediaType;
            Response.ContentLength = length;
            Response.Headers[HeaderNames.ContentDisposition] = new ContentDispositionHeaderValue("attachment")
            {
                FileName = result.FileName
            }.ToString();
            await _store.DownloadAsync(key, Response.Body, offset, length, ct);
            return new EmptyResult();
        }

        [HttpDelete("{handle}")]
        public async Task<IActionResult> Delete(string handle, CancellationToken ct)
        {
            var (id, _, refusal) = await Resolve(handle, ct);
            if (refusal != null) return refusal;
            await _store.DeletePrefixAsync(ReportStoreLayout.Prefix(id), ct);
            _logger.LogInformation("v2 report {Id} deleted", id);
            return NoContent();
        }

        // ------------------------------------------------------------------ helpers

        private async Task<(string Id, StoredRequest Stored, IActionResult Refusal)> Resolve(string handle, CancellationToken ct)
        {
            if (!PollTokenProtector.TryUnprotect(handle, User, _configuration, out var id))
                return (null, null, Problem(StatusCodes.Status404NotFound, "No such report."));
            try
            {
                id = ReportStoreLayout.CheckId(id);
            }
            catch (ArgumentException)
            {
                return (null, null, Problem(StatusCodes.Status404NotFound, "No such report."));
            }
            var stored = await ReportStoreLayout.ReadJsonAsync<StoredRequest>(_store, ReportStoreLayout.RequestKey(id), ct);
            // The handle binds the caller when a signing key is set; the stored owner binds it
            // whether or not one is.
            if (stored == null || !string.Equals(stored.Owner ?? "", PollTokenProtector.OwnerOf(User), StringComparison.Ordinal))
                return (null, null, Problem(StatusCodes.Status404NotFound, "No such report."));
            return (id, stored, null);
        }

        /// <summary>The bytes of every table segment the report has stored, leaving out <paramref name="except"/>.</summary>
        private async Task<long> StoredTableBytes(string id, string except, CancellationToken ct)
        {
            var items = await _store.ListAsync(ReportStoreLayout.TablesPrefix(id), ct);
            return items
                .Where(i => i.Key != except && ReportStoreLayout.TryParseSegmentKey(id, i.Key, out _, out _, out _))
                .Sum(i => i.Size);
        }

        private async Task DeleteSegment(string key)
        {
            // The column list goes first: without it the segment no longer counts as uploaded.
            await _store.DeleteAsync(key + ".json", CancellationToken.None);
            await _store.DeleteAsync(key, CancellationToken.None);
        }

        private async Task<bool> IsSubmitted(string id, CancellationToken ct)
        {
            if (await _store.GetInfoAsync(ReportStoreLayout.ManifestKey(id), ct) != null) return true;
            var (_, status, _) = await Queue().Get(id);
            return status != WorkItemStatus.Unknown;
        }

        private async Task<ReportStatusV2> BuildStatus(string handle, string id, StoredRequest stored, CancellationToken ct)
        {
            var status = new ReportStatusV2 { Id = handle, CreatedUtc = stored.CreatedUtc };
            var manifest = await ReportStoreLayout.ReadJsonAsync<StoredManifest>(_store, ReportStoreLayout.ManifestKey(id), ct);
            if (manifest != null)
            {
                status.Backend = manifest.Backend;
                status.BackendReason = manifest.BackendReason;
                status.SubmittedUtc = manifest.SubmittedUtc;
                status.Tables = manifest.Tables;
            }

            var result = await ReportStoreLayout.ReadJsonAsync<StoredResult>(_store, ReportStoreLayout.ResultKey(id), ct);
            if (result != null)
            {
                status.Status = ReportStateV2.Completed;
                status.Format = result.Extension;
                status.MediaType = result.MediaType;
                status.OutputBytes = result.Bytes;
                status.CompletedUtc = result.CompletedUtc;
                return status;
            }

            var (_, queueStatus, error) = await Queue().Get(id);
            switch (queueStatus)
            {
                case WorkItemStatus.Pending: status.Status = ReportStateV2.Pending; break;
                case WorkItemStatus.Processing: status.Status = ReportStateV2.Processing; break;
                case WorkItemStatus.Failed:
                    status.Status = ReportStateV2.Failed;
                    status.Error = string.IsNullOrWhiteSpace(error) ? "Report generation failed." : error;
                    break;
                case WorkItemStatus.Completed:
                    // Recorded complete while its result is not yet visible in the store.
                    status.Status = ReportStateV2.Processing;
                    break;
                default:
                    if (manifest != null)
                    {
                        status.Status = ReportStateV2.Expired;
                    }
                    else
                    {
                        status.Status = ReportStateV2.Uploading;
                        status.Tables = (await ListTables(id, ct)).Select(ToInfo).ToList();
                    }
                    break;
            }
            return status;
        }

        private sealed class UploadedTable
        {
            public string TableName;
            public string SubReportName;
            public List<UploadedSegment> Segments = new List<UploadedSegment>();
        }

        private sealed class UploadedSegment
        {
            public int Number;
            public string Key;
            public long Bytes;
            public List<ColumnInfoV2> Columns = new List<ColumnInfoV2>();
        }

        private async Task<List<UploadedTable>> ListTables(string id, CancellationToken ct)
        {
            var items = await _store.ListAsync(ReportStoreLayout.TablesPrefix(id), ct);
            var byKey = items.ToDictionary(i => i.Key, StringComparer.Ordinal);
            var tables = new Dictionary<(string, string), UploadedTable>();
            foreach (var item in items)
            {
                if (!ReportStoreLayout.TryParseSegmentKey(id, item.Key, out var sub, out var table, out var number)) continue;
                // A segment counts once its column list is written, after the data itself.
                if (!byKey.ContainsKey(item.Key + ".json")) continue;
                if (!tables.TryGetValue((sub, table), out var t))
                    tables[(sub, table)] = t = new UploadedTable { TableName = table, SubReportName = sub };
                var columns = await ReportStoreLayout.ReadJsonAsync<List<ColumnInfoV2>>(_store, item.Key + ".json", ct) ?? new List<ColumnInfoV2>();
                t.Segments.Add(new UploadedSegment { Number = number, Key = item.Key, Bytes = item.Size, Columns = columns });
            }
            return tables.Values.OrderBy(t => t.SubReportName ?? "", StringComparer.Ordinal).ThenBy(t => t.TableName, StringComparer.Ordinal).ToList();
        }

        private static TableInfoV2 ToInfo(UploadedTable t) => new TableInfoV2
        {
            TableName = t.TableName,
            SubReportName = t.SubReportName,
            Bytes = t.Segments.Sum(s => s.Bytes),
            Columns = t.Segments.OrderBy(s => s.Number).FirstOrDefault()?.Columns ?? new List<ColumnInfoV2>()
        };

        private static string Label(UploadedTable t) => t.SubReportName == null ? $"'{t.TableName}'" : $"'{t.SubReportName}/{t.TableName}'";

        private async Task TryDeleteReport(string id)
        {
            try { await _store.DeletePrefixAsync(ReportStoreLayout.Prefix(id), CancellationToken.None); }
            catch (Exception ex) { _logger.LogWarning("v2 report {Id}: could not remove a refused report: {Message}", id, ForLog(ex.Message)); }
        }

        // Table names come from the URL, and routing reasons and exception messages can quote
        // names from an uploaded template: none may start a new line in the log.
        private static string ForLog(string value) =>
            Regex.Replace(value ?? "", @"[\p{C}\u2028\u2029]", " ");

        private IActionResult Json(int statusCode, object value) =>
            new ContentResult
            {
                StatusCode = statusCode,
                ContentType = "application/json; charset=utf-8",
                Content = JsonConvert.SerializeObject(value, JsonOut)
            };

        private IActionResult Problem(int statusCode, string detail) =>
            new ContentResult
            {
                StatusCode = statusCode,
                ContentType = "application/problem+json; charset=utf-8",
                Content = JsonConvert.SerializeObject(new { status = statusCode, title = ReasonPhrases.GetReasonPhrase(statusCode), detail }, JsonOut)
            };

        private static async Task<string> ReadLimitedString(Stream body, int limit, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
            {
                if (ms.Length + read > limit) return null;
                ms.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        /// <summary>
        /// The first message of an Arrow IPC stream (its schema), as bytes, read from the
        /// front of <paramref name="body"/> without reading further.
        /// </summary>
        private static async Task<byte[]> ReadSchemaMessage(Stream body, CancellationToken ct)
        {
            var prefix = await ReadExactly(body, 8, ct);
            if (Encoding.ASCII.GetString(prefix, 0, 6) == "ARROW1")
                throw new InvalidDataException("This is the Arrow file format; send the Arrow IPC stream format instead.");
            int headerLength, metadataLength;
            if (BitConverter.ToUInt32(prefix, 0) == 0xFFFFFFFF)
            {
                headerLength = 8;
                metadataLength = BitConverter.ToInt32(prefix, 4);
            }
            else
            {
                // The pre-1.0 format, with no continuation marker.
                headerLength = 4;
                metadataLength = BitConverter.ToInt32(prefix, 0);
            }
            if (metadataLength <= 0 || metadataLength > MaxSchemaBytes)
                throw new InvalidDataException("The body is not an Arrow IPC stream: it does not start with a schema message.");
            var rest = await ReadExactly(body, headerLength + metadataLength - 8, ct);
            var head = new byte[prefix.Length + rest.Length];
            Buffer.BlockCopy(prefix, 0, head, 0, prefix.Length);
            Buffer.BlockCopy(rest, 0, head, prefix.Length, rest.Length);
            return head;
        }

        private static async Task<byte[]> ReadExactly(Stream stream, int count, CancellationToken ct)
        {
            var buffer = new byte[Math.Max(0, count)];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await stream.ReadAsync(buffer, total, buffer.Length - total, ct);
                if (read == 0) throw new EndOfStreamException("The body ended before the Arrow schema did.");
                total += read;
            }
            return buffer;
        }
    }

    internal sealed class PayloadTooLargeException : IOException
    {
        public PayloadTooLargeException(long limit) : base($"The body is larger than {limit} bytes.") { }
    }

    /// <summary>Bytes already read, then the rest of the stream.</summary>
    internal sealed class PrefixedStream : Stream
    {
        private readonly byte[] _prefix;
        private readonly Stream _inner;
        private int _position;

        public PrefixedStream(byte[] prefix, Stream inner) { _prefix = prefix; _inner = inner; }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_position < _prefix.Length)
            {
                int n = Math.Min(count, _prefix.Length - _position);
                Buffer.BlockCopy(_prefix, _position, buffer, offset, n);
                _position += n;
                return n;
            }
            return await _inner.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position < _prefix.Length)
            {
                int n = Math.Min(buffer.Length, _prefix.Length - _position);
                _prefix.AsMemory(_position, n).CopyTo(buffer);
                _position += n;
                return n;
            }
            return await _inner.ReadAsync(buffer, cancellationToken);
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count).GetAwaiter().GetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Fails a read once more than the limit has been read, so an oversized body stops early.</summary>
    internal sealed class LimitedStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        private long _read;

        public LimitedStream(Stream inner, long limit) { _inner = inner; _limit = limit; }

        private int Count(int n)
        {
            _read += n;
            if (_read > _limit) throw new PayloadTooLargeException(_limit);
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Count(await _inner.ReadAsync(buffer, offset, count, cancellationToken));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await _inner.ReadAsync(buffer, cancellationToken));
        public override int Read(byte[] buffer, int offset, int count) => Count(_inner.Read(buffer, offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
