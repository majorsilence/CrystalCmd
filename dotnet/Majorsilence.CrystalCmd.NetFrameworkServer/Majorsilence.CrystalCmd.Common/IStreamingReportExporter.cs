using System;
using System.Collections.Generic;
using System.Linq;

namespace Majorsilence.CrystalCmd.Common
{
    /// <summary>
    /// A backend that renders from tables on disk (v2 requests) and writes its output to
    /// disk, so neither the data nor the rendered document has to be held in a byte array
    /// on its way through CrystalCmd.
    /// </summary>
    public interface IStreamingReportExporter
    {
        /// <param name="reportPath">Path to the .rpt template on disk.</param>
        /// <param name="data">Parameters, overrides and the export type. Its CSV tables are not used.</param>
        /// <param name="tables">The tables to bind, each one or more Apache Arrow IPC stream files.</param>
        /// <param name="outputPathWithoutExtension">Where to write the output; the backend adds the extension.</param>
        ReportFileExport ExportToFile(string reportPath, Data data, IReadOnlyList<TableSource> tables,
            string outputPathWithoutExtension);
    }

    /// <summary>A table to bind: Apache Arrow IPC stream files ("segments") read in order as one table.</summary>
    public sealed class TableSource
    {
        public TableSource(string tableName, string subReportName, IEnumerable<string> segmentPaths)
        {
            TableName = tableName ?? throw new ArgumentNullException(nameof(tableName));
            SubReportName = string.IsNullOrEmpty(subReportName) ? null : subReportName;
            SegmentPaths = (segmentPaths ?? throw new ArgumentNullException(nameof(segmentPaths))).ToList();
            if (SegmentPaths.Count == 0) throw new ArgumentException("A table needs at least one segment.", nameof(segmentPaths));
        }

        /// <summary>
        /// The table's name in the template, or its index there, counted from 0. The RptEngine
        /// worker counts from 1 when no table of the report is sent as 0; the main report and
        /// each subreport are looked at separately.
        /// </summary>
        public string TableName { get; }

        /// <summary>The subreport it binds to; null for the main report.</summary>
        public string SubReportName { get; }

        public IReadOnlyList<string> SegmentPaths { get; }

        public bool IsSubReport => SubReportName != null;

        /// <summary>A reader over every segment, in order. The caller disposes it.</summary>
        public V2.ArrowDataReader OpenReader() => V2.ArrowDataReader.OpenFiles(SegmentPaths);
    }

    /// <summary>The rendered output: where it was written, its extension (no dot) and media type.</summary>
    public sealed class ReportFileExport
    {
        public ReportFileExport(string filePath, string extension, string mediaType)
        {
            FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
            Extension = extension ?? throw new ArgumentNullException(nameof(extension));
            MediaType = mediaType ?? throw new ArgumentNullException(nameof(mediaType));
        }

        public string FilePath { get; }
        public string Extension { get; }
        public string MediaType { get; }
    }
}
