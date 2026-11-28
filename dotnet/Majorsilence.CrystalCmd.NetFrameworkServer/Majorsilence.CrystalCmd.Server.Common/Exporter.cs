using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web;
using System.Web.UI.WebControls;
using System.Windows.Documents;
using System.Xml.Linq;
using ChoETL;
using CrystalDecisions.CrystalReports.Engine;
using CrystalDecisions.Shared;
using Microsoft.Extensions.Logging;


namespace Majorsilence.CrystalCmd.Server.Common
{
    public class Exporter : CrystalCmd.Common.IReportExporter, CrystalCmd.Common.IStreamingReportExporter
    {
        private readonly ILogger _logger;
        public Exporter(ILogger logger)
        {
            _logger = logger;
        }

        /// <summary>
        /// A v2 report: tables from Arrow segment files, and the output exported straight to
        /// its file rather than read back into memory.
        /// </summary>
        public CrystalCmd.Common.ReportFileExport ExportToFile(string reportPath, CrystalCmd.Common.Data data,
            IReadOnlyList<CrystalCmd.Common.TableSource> tables, string outputPathWithoutExtension)
        {
            var format = ResolveFormat(data.ExportAs);
            string path = outputPathWithoutExtension + "." + format.Item2;
            var crystalWrapper = new CrystalDocumentWrapper(_logger);
            using (var reportClientDocument = crystalWrapper.Create(reportPath, data, tables))
            {
                reportClientDocument.ExportToDisk(format.Item1, path);
                reportClientDocument.Close();
            }
            return new CrystalCmd.Common.ReportFileExport(path, format.Item2, format.Item3);
        }

        public CrystalCmd.Common.ReportExport Export(string reportPath, CrystalCmd.Common.Data data)
        {
            var result = exportReportToStream(reportPath, data);
            return new CrystalCmd.Common.ReportExport(result.Item1, result.Item2, result.Item3);
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="reportPath"></param>
        /// <param name="datafile"></param>
        /// <returns>byte array, file extension, mimetype</returns>
        public Tuple<byte[], string, string> exportReportToStream(string reportPath, CrystalCmd.Common.Data datafile)
        {
            var crystalWrapper = new CrystalDocumentWrapper(_logger);
            using (var reportClientDocument = crystalWrapper.Create(reportPath, datafile))
            {
                var result = Export(datafile.ExportAs, reportClientDocument);
                reportClientDocument?.Close();
                return result;
            }
        }

        /// <summary>The Crystal export format, file extension and media type for an export type.</summary>
        private static Tuple<CrystalDecisions.Shared.ExportFormatType, string, string> ResolveFormat(CrystalCmd.Common.ExportTypes expFormatType)
        {
            CrystalDecisions.Shared.ExportFormatType exp;
            string fileExt;
            string mimetype;

            switch (expFormatType)
            {
                case CrystalCmd.Common.ExportTypes.CSV:
                    exp = CrystalDecisions.Shared.ExportFormatType.CharacterSeparatedValues;
                    fileExt = "csv";
                    mimetype = "text/csv";
                    break;
                case CrystalCmd.Common.ExportTypes.CrystalReport:
                    exp = CrystalDecisions.Shared.ExportFormatType.CrystalReport;
                    fileExt = "rpt";
                    mimetype = "application/octet-stream";
                    break;
                case CrystalCmd.Common.ExportTypes.Excel:
                    exp = CrystalDecisions.Shared.ExportFormatType.Excel;
                    fileExt = "xls";
                    mimetype = "application/vnd.ms-excel";
                    break;
                case CrystalCmd.Common.ExportTypes.ExcelDataOnly:
                    exp = CrystalDecisions.Shared.ExportFormatType.ExcelRecord;
                    fileExt = "xls";
                    mimetype = "application/vnd.ms-excel";
                    break;
                case CrystalCmd.Common.ExportTypes.PDF:
                    exp = CrystalDecisions.Shared.ExportFormatType.PortableDocFormat;
                    fileExt = "pdf";
                    mimetype = "application/pdf";
                    break;
                case CrystalCmd.Common.ExportTypes.RichText:
                    exp = CrystalDecisions.Shared.ExportFormatType.RichText;
                    fileExt = "rtf";
                    mimetype = "application/rtf";
                    break;
                case CrystalCmd.Common.ExportTypes.TEXT:
                    exp = CrystalDecisions.Shared.ExportFormatType.Text;
                    fileExt = "txt";
                    mimetype = "text/plain";
                    break;
                case CrystalCmd.Common.ExportTypes.WordDoc:
                    exp = CrystalDecisions.Shared.ExportFormatType.WordForWindows;
                    fileExt = "doc";
                    mimetype = "application/msword";
                    break;
                default:
                    exp = CrystalDecisions.Shared.ExportFormatType.PortableDocFormat;
                    fileExt = "pdf";
                    mimetype = "application/pdf";
                    break;
            }

            return Tuple.Create(exp, fileExt, mimetype);
        }

        private Tuple<byte[], string, string> Export(CrystalCmd.Common.ExportTypes expFormatType, ReportDocument rpt)
        {
            var format = ResolveFormat(expFormatType);
            var exp = format.Item1;
            string fileExt = format.Item2;
            string mimetype = format.Item3;

            string workingDir = WorkingFolder.GetMajorsilenceTempFolder();
            System.IO.Directory.CreateDirectory(workingDir);
            string fileName = Path.Combine(workingDir, $"{Guid.NewGuid().ToString()}.{fileExt}");
            rpt.ExportToDisk(exp, fileName);

            byte[] myData = File.ReadAllBytes(fileName);

            try
            {
                System.IO.File.Delete(fileName);
            }
            catch (Exception ex)
            {
                // fixme: data cleanup
                _logger.LogWarning(ex, "Failed to delete temporary export file {FileName}", fileName);
            }

            return Tuple.Create(myData, fileExt, mimetype);
        }
    }
}