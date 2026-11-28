using System.Collections.Generic;

namespace Majorsilence.CrystalCmd.WorkQueues
{
    public class QueueItem
    {
        public string Id { get; set; }
        public byte[] ReportTemplate { get; set; }
        public CrystalCmd.Common.Data Data { get; set; }

        /// <summary>
        /// Set for a v2 report: its template and tables are in the shared file store, not in
        /// this item, and its output goes back there. Null for a v1 report.
        /// </summary>
        public StoredReport? Stored { get; set; }
    }

    /// <summary>Where a v2 report's template and tables are in the file store.</summary>
    public class StoredReport
    {
        public string TemplateKey { get; set; } = "";
        public List<StoredTable> Tables { get; set; } = new List<StoredTable>();
    }

    public class StoredTable
    {
        public string TableName { get; set; } = "";

        /// <summary>The subreport it binds to; null for the main report.</summary>
        public string? SubReportName { get; set; }

        /// <summary>The table's Arrow stream segments, in order.</summary>
        public List<string> SegmentKeys { get; set; } = new List<string>();
    }
}
