using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace Majorsilence.CrystalCmd.Common.V2
{
    /// <summary>Where a v2 report is in its life.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum ReportStateV2
    {
        /// <summary>Created; tables may still be uploaded. Nothing renders until it is submitted.</summary>
        Uploading,
        /// <summary>Submitted and waiting for a worker.</summary>
        Pending,
        /// <summary>A worker is rendering it.</summary>
        Processing,
        /// <summary>Rendered; the output can be downloaded.</summary>
        Completed,
        /// <summary>Rendering failed; <see cref="ReportStatusV2.Error"/> says why.</summary>
        Failed,
        /// <summary>Submitted, but the queue no longer knows it and no output was kept.</summary>
        Expired
    }

    /// <summary>The body of every v2 report response.</summary>
    public class ReportStatusV2
    {
        /// <summary>The report's handle: use it in every later call. Bound to the caller who created it.</summary>
        public string Id { get; set; }

        public ReportStateV2 Status { get; set; }

        public string Error { get; set; }

        /// <summary>The backend the server routed it to, once submitted.</summary>
        public string Backend { get; set; }

        public string BackendReason { get; set; }

        /// <summary>The output's file extension (no dot), once completed.</summary>
        public string Format { get; set; }

        public string MediaType { get; set; }

        /// <summary>The output's size in bytes, once completed.</summary>
        public long? OutputBytes { get; set; }

        public DateTime? CreatedUtc { get; set; }
        public DateTime? SubmittedUtc { get; set; }
        public DateTime? CompletedUtc { get; set; }

        public List<TableInfoV2> Tables { get; set; } = new List<TableInfoV2>();
    }

    /// <summary>A table uploaded to a v2 report.</summary>
    public class TableInfoV2
    {
        public string TableName { get; set; }

        /// <summary>The subreport it binds to, or null for the main report.</summary>
        public string SubReportName { get; set; }

        public long Bytes { get; set; }

        public List<ColumnInfoV2> Columns { get; set; } = new List<ColumnInfoV2>();
    }

    public class ColumnInfoV2
    {
        public string Name { get; set; }

        /// <summary>The .NET type the column binds as, e.g. System.Int32.</summary>
        public string Type { get; set; }
    }

    /// <summary>The v2 wire constants shared by the server and its clients.</summary>
    public static class ReportsV2Api
    {
        /// <summary>Route prefix for the v2 reports resource.</summary>
        public const string RoutePrefix = "v2/reports";

        /// <summary>The media type of an uploaded table: an Apache Arrow IPC stream.</summary>
        public const string ArrowStreamMediaType = "application/vnd.apache.arrow.stream";

        /// <summary>Multipart part names for <c>POST /v2/reports</c>.</summary>
        public const string RequestPartName = "request";
        public const string TemplatePartName = "template";
    }
}
