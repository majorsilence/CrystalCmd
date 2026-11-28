using System.Globalization;
using System.Text;
using Majorsilence.CrystalCmd.Storage;
using Newtonsoft.Json;

namespace Majorsilence.CrystalCmd.WorkQueues.V2
{
    /// <summary>
    /// Where a v2 report's files live in the shared file store. The API writes the request,
    /// template and table segments; a worker reads them, writes the output and the result.
    /// Everything for one report is under <c>reports/{id}/</c>, so it can be removed at once.
    /// </summary>
    /// <remarks>
    /// <code>
    /// reports/{id}/request.json
    /// reports/{id}/template.rpt
    /// reports/{id}/tables/main/{table}/{segment}.arrow
    /// reports/{id}/tables/sub/{subreport}/{table}/{segment}.arrow
    /// reports/{id}/manifest.json     written at submit
    /// reports/{id}/output/{file}     written by the worker
    /// reports/{id}/result.json       written by the worker, last
    /// </code>
    /// Table and subreport names are base64url encoded, so any name is a safe key segment.
    /// </remarks>
    public static class ReportStoreLayout
    {
        public const string Root = "reports";
        private const string Main = "main";
        private const string Sub = "sub";
        private const string SegmentExtension = ".arrow";

        /// <summary>Longest table or subreport name accepted, so encoded keys stay well under file name limits.</summary>
        public const int MaxNameLength = 128;

        /// <summary>Most segments one table may have.</summary>
        public const int MaxSegments = 100_000;

        public static string Prefix(string id) => Root + "/" + CheckId(id);
        public static string RequestKey(string id) => Prefix(id) + "/request.json";
        public static string TemplateKey(string id) => Prefix(id) + "/template.rpt";
        public static string ManifestKey(string id) => Prefix(id) + "/manifest.json";
        public static string ResultKey(string id) => Prefix(id) + "/result.json";
        public static string TablesPrefix(string id) => Prefix(id) + "/tables";
        public static string OutputKey(string id, string fileName) => Prefix(id) + "/output/" + FileStoreKey.Validate(fileName);

        public static string SegmentKey(string id, string? subReportName, string tableName, int segment)
        {
            if (segment < 0 || segment >= MaxSegments)
                throw new ArgumentOutOfRangeException(nameof(segment), $"A segment number is from 0 to {MaxSegments - 1}.");
            string name = segment.ToString("D6", CultureInfo.InvariantCulture) + SegmentExtension;
            return string.IsNullOrEmpty(subReportName)
                ? $"{TablesPrefix(id)}/{Main}/{Encode(tableName)}/{name}"
                : $"{TablesPrefix(id)}/{Sub}/{Encode(subReportName!)}/{Encode(tableName)}/{name}";
        }

        /// <summary>Reads a segment key back into its table, subreport and number; false for any other key.</summary>
        public static bool TryParseSegmentKey(string id, string key, out string? subReportName, out string tableName, out int segment)
        {
            subReportName = null;
            tableName = "";
            segment = -1;
            var prefix = TablesPrefix(id) + "/";
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || !key.EndsWith(SegmentExtension, StringComparison.Ordinal))
                return false;
            var parts = key.Substring(prefix.Length).Split('/');
            string number = parts[parts.Length - 1].Substring(0, parts[parts.Length - 1].Length - SegmentExtension.Length);
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out segment)) return false;
            try
            {
                if (parts.Length == 3 && parts[0] == Main)
                {
                    tableName = Decode(parts[1]);
                    return true;
                }
                if (parts.Length == 4 && parts[0] == Sub)
                {
                    subReportName = Decode(parts[1]);
                    tableName = Decode(parts[2]);
                    return true;
                }
            }
            catch (FormatException)
            {
            }
            return false;
        }

        /// <summary>True when <paramref name="key"/> is under report <paramref name="id"/>'s prefix.</summary>
        public static bool Belongs(string id, string key) =>
            key.StartsWith(Prefix(id) + "/", StringComparison.Ordinal) && IsValidKey(key);

        private static bool IsValidKey(string key)
        {
            try { FileStoreKey.Validate(key); return true; }
            catch (ArgumentException) { return false; }
        }

        /// <summary>
        /// A report id is a GUID; anything else is refused before it becomes a key. Returns the
        /// parsed GUID's own text, so nothing of the caller's string is carried on.
        /// </summary>
        public static string CheckId(string id)
        {
            if (!Guid.TryParseExact(id, "D", out var parsed))
                throw new ArgumentException($"'{id}' is not a report id.", nameof(id));
            return parsed.ToString("D");
        }

        public static string CheckName(string name, string what)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException($"A {what} name cannot be empty.");
            if (name.Length > MaxNameLength)
                throw new ArgumentException($"A {what} name cannot be longer than {MaxNameLength} characters.");
            if (name.Any(char.IsControl))
                throw new ArgumentException($"A {what} name cannot contain control characters.");
            return name;
        }

        private static string Encode(string name) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(name)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static string Decode(string encoded)
        {
            var s = encoded.Replace('-', '+').Replace('_', '/');
            s += new string('=', (4 - s.Length % 4) % 4);
            return Encoding.UTF8.GetString(Convert.FromBase64String(s));
        }

        // ------------------------------------------------------------ JSON documents

        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.None,
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            NullValueHandling = NullValueHandling.Ignore,
        };

        public static async Task WriteJsonAsync<T>(IFileStore store, string key, T value, CancellationToken ct = default)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value, Formatting.Indented, JsonSettings));
            using var ms = new MemoryStream(bytes);
            await store.UploadAsync(key, ms, ct).ConfigureAwait(false);
        }

        /// <summary>The document at <paramref name="key"/>, or default when there is none.</summary>
        public static async Task<T?> ReadJsonAsync<T>(IFileStore store, string key, CancellationToken ct = default) where T : class
        {
            using var ms = new MemoryStream();
            try
            {
                await store.DownloadAsync(key, ms, 0, null, ct).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            return JsonConvert.DeserializeObject<T>(Encoding.UTF8.GetString(ms.ToArray()), JsonSettings);
        }
    }

    /// <summary>What the worker writes once a v2 report is rendered and its output stored.</summary>
    public sealed class StoredResult
    {
        public string FileName { get; set; } = "";
        public string Extension { get; set; } = "";
        public string MediaType { get; set; } = "";
        public long Bytes { get; set; }
        public DateTime CompletedUtc { get; set; }
    }

    /// <summary>The created report: its owner and when, alongside the request.</summary>
    public sealed class StoredRequest
    {
        public string Owner { get; set; } = "";
        public DateTime CreatedUtc { get; set; }
        public Common.V2.ReportRequestV2 Request { get; set; } = new Common.V2.ReportRequestV2();
    }

    /// <summary>Written at submit: the tables as submitted and where the report was routed.</summary>
    public sealed class StoredManifest
    {
        public DateTime SubmittedUtc { get; set; }
        public string Backend { get; set; } = "";
        public string BackendReason { get; set; } = "";
        public List<Common.V2.TableInfoV2> Tables { get; set; } = new List<Common.V2.TableInfoV2>();
    }
}
