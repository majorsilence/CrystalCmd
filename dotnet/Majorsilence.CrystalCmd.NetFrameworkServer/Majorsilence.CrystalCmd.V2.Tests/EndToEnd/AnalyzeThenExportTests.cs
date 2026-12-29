using System.Data;
using System.Net;
using System.Text;
using Majorsilence.CrystalCmd.Client;
using Majorsilence.CrystalCmd.Common;
using Newtonsoft.Json;

namespace Majorsilence.CrystalCmd.V2.Tests.EndToEnd;

/// <summary>
/// A caller that knows nothing of a template asks <c>/analyzer</c> which tables it reads, and
/// pushes those to <c>/export</c>. The template here reads several, as do its subreports.
/// </summary>
[TestFixture]
[NonParallelizable]
public class AnalyzeThenExportTests
{
    private const string Receipt = "several_tables_with_subreports.rpt";

    private V2Server _server = null!;

    [OneTimeSetUp]
    public void Start()
    {
        _server = new V2Server();
        _server.StartWorker(QueueChannels.RptEngineAnalyzer);
    }

    [OneTimeTearDown]
    public async Task Stop() => await _server.DisposeAsync();

    private static FileStream OpenTemplate() => File.OpenRead(Path.Combine(AppContext.BaseDirectory, Receipt));

    // One row for each table the analysis lists, its values naming the column they are for.
    private static DataTable OneRow(string table, IEnumerable<string> columns)
    {
        var rows = new DataTable(table);
        foreach (var column in columns) rows.Columns.Add(column, typeof(string));
        rows.Rows.Add(columns.Select(c => (object)("ZZZ-" + c)).ToArray());
        return rows;
    }

    private async Task<(HttpStatusCode Status, string Body)> Export(Data data)
    {
        using var http = _server.Http();
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(JsonConvert.SerializeObject(data), Encoding.UTF8, "application/json"), "reportdata");
        form.Add(new StreamContent(OpenTemplate()), "reporttemplate", "report.rpt");
        using var response = await http.PostAsync("export", form);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [TestCase(false, TestName = "WhatTheAnalysisLists_IsWhatTheExportTakes")]
    [TestCase(true, TestName = "WhatThePolledAnalysisLists_IsWhatTheExportTakes")]
    public async Task WhatTheAnalysisLists_IsWhatTheExportTakes(bool polling)
    {
        using var http = _server.Http();
        using var template = OpenTemplate();
        var analyzer = new ReportAnalyzer(template, http, username: V2Server.User, password: V2Server.Password, serverUrl: "http://localhost");

        var analysis = await analyzer.FullAnalysis(CancellationToken.None, polling);

        Assert.That(analysis.DataTables.Select(t => t.DataTableName), Is.EquivalentTo(new[] { "Company", "ReceiptLines" }));

        var data = new Data { ExportAs = ExportTypes.RichText };
        foreach (var table in analysis.DataTables)
            data.AddData(table.DataTableName, OneRow(table.DataTableName, table.ColumnNames));
        foreach (var subreport in analysis.SubReports)
            foreach (var table in subreport.DataTables)
                data.AddData(subreport.SubreportName, table.DataTableName, OneRow(table.DataTableName, table.ColumnNames));

        var (status, body) = await Export(data);

        Assert.That(status, Is.EqualTo(HttpStatusCode.OK), body);
        Assert.That(body, Does.Contain("ZZZ-CompanyName").And.Contain("ZZZ-Item").And.Contain("ZZZ-TaxName"));
    }

    // Only the analysis is let through: rendering the template still needs each table.
    [Test]
    public async Task AnExportThatPushesNoTables_IsStillRefused()
    {
        var (status, body) = await Export(new Data());

        Assert.That(status, Is.EqualTo(HttpStatusCode.BadRequest), body);
        Assert.That(body, Does.Contain("the report reads 2 tables and the request pushes 0"));
    }
}
