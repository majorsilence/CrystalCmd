using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace Majorsilence.CrystalCmd.Common.V2
{
    /// <summary>
    /// The options half of a v2 report request: everything a report needs except its
    /// template and its tables. Tables never travel in here; each is uploaded on its own as
    /// an Apache Arrow IPC stream (see <see cref="ArrowTableWriter"/>), so a request of any
    /// size is a few kilobytes of JSON plus files streamed to disk.
    /// </summary>
    public class ReportRequestV2
    {
        [JsonConverter(typeof(StringEnumConverter))]
        public ExportTypes ExportAs { get; set; } = ExportTypes.PDF;

        /// <summary>Which rendering backend to use; unset means the server's default.</summary>
        [JsonConverter(typeof(StringEnumConverter))]
        public RenderBackend? Backend { get; set; }

        public string TraceId { get; set; }
        public string RecordSelectionFormula { get; set; }

        public Dictionary<string, object> Parameters { get; set; } = new Dictionary<string, object>();
        public List<SubReportParameters> SubReportParameters { get; set; } = new List<SubReportParameters>();
        public List<MoveObjects> MoveObjectPosition { get; set; } = new List<MoveObjects>();

        /// <summary>Object name, true to suppress.</summary>
        public Dictionary<string, bool> Suppress { get; set; } = new Dictionary<string, bool>();
        /// <summary>Object name, new width.</summary>
        public Dictionary<string, int> Resize { get; set; } = new Dictionary<string, int>();
        /// <summary>Formula field name, new formula text.</summary>
        public Dictionary<string, string> FormulaFieldText { get; set; } = new Dictionary<string, string>();
        /// <summary>Object name, true to let it grow.</summary>
        public Dictionary<string, bool> CanGrow { get; set; } = new Dictionary<string, bool>();
        /// <summary>Table name, field name.</summary>
        public Dictionary<string, string> SortByField { get; set; } = new Dictionary<string, string>();
        /// <summary>Object name, new text.</summary>
        public Dictionary<string, string> ObjectText { get; set; } = new Dictionary<string, string>();

        /// <summary>Main report tables to bind with no rows, using the template's own columns.</summary>
        public List<string> EmptyTables { get; set; } = new List<string>();

        /// <summary>Subreport tables to bind with no rows.</summary>
        public List<SubReportTableName> EmptySubReportTables { get; set; } = new List<SubReportTableName>();

        /// <summary>
        /// The request in the shape the rendering backends take. Tables are not part of it;
        /// the worker binds them from the uploaded Arrow streams.
        /// </summary>
        public Data ToData()
        {
            var data = new Data
            {
                ExportAs = ExportAs,
                Backend = Backend,
                TraceId = TraceId,
                RecordSelectionFormula = RecordSelectionFormula,
            };

            Copy(Parameters, data.Parameters);
            Copy(Suppress, data.Suppress);
            Copy(Resize, data.Resize);
            Copy(FormulaFieldText, data.FormulaFieldText);
            Copy(CanGrow, data.CanGrow);
            Copy(SortByField, data.SortByField);
            Copy(ObjectText, data.ObjectText);

            foreach (var p in SubReportParameters ?? Enumerable.Empty<SubReportParameters>())
                data.SubReportParameters.Add(p);
            foreach (var m in MoveObjectPosition ?? Enumerable.Empty<MoveObjects>())
                data.MoveObjectPosition.Add(m);
            foreach (var t in EmptyTables ?? Enumerable.Empty<string>())
                data.EmptyDataTables.Add(t);
            foreach (var t in EmptySubReportTables ?? Enumerable.Empty<SubReportTableName>())
                data.EmptySubReportDataTables.Add(new SubReports { ReportName = t.ReportName, TableName = t.TableName });

            return data;
        }

        private static void Copy<TValue>(Dictionary<string, TValue> from, Dictionary<string, TValue> to)
        {
            if (from == null) return;
            foreach (var kv in from)
                to[kv.Key] = kv.Value;
        }
    }

    public class SubReportTableName
    {
        public string ReportName { get; set; }
        public string TableName { get; set; }
    }
}
