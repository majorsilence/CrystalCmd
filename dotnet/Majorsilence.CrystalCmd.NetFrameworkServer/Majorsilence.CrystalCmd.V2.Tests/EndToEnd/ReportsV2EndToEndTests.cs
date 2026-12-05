using System.Data;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Majorsilence.CrystalCmd.Client;
using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.Common.V2;
using Majorsilence.CrystalCmd.WorkQueues;
using Majorsilence.CrystalCmd.WorkQueues.V2;
using Newtonsoft.Json;

namespace Majorsilence.CrystalCmd.V2.Tests.EndToEnd;

/// <summary>
/// /v2/reports through the real server and a real RptEngine worker: a report goes in as a
/// template, options and Arrow tables, and a document comes out.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ReportsV2EndToEndTests
{
    private V2Server _server = null!;

    [OneTimeSetUp]
    public void Start() => _server = new V2Server();

    [OneTimeTearDown]
    public async Task Stop() => await _server.DisposeAsync();

    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, name);

    private static DataTable Employees(int extraRows = 0)
    {
        var dt = new DataTable();
        dt.Columns.Add("EMPLOYEE_ID", typeof(int));
        dt.Columns.Add("LAST_NAME", typeof(string));
        dt.Rows.Add(1, "ZZZ-PUSHED-SMITH");
        dt.Rows.Add(2, "ZZZ-PUSHED-JONES");
        for (int i = 0; i < extraRows; i++) dt.Rows.Add(100 + i, "ZZZ-EXTRA-" + i);
        return dt;
    }

    private static byte[] ArrowBytes(DataTable table)
    {
        using var ms = new MemoryStream();
        ArrowTableWriter.WriteAsync(table, ms).GetAwaiter().GetResult();
        return ms.ToArray();
    }

    private static ByteArrayContent ArrowContent(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(ReportsV2Api.ArrowStreamMediaType);
        return content;
    }

    private async Task<string> CreateReport(string template = "the_dotnet_dataset_report.rpt", ReportRequestV2? request = null)
    {
        using var client = _server.Client();
        using var rpt = File.OpenRead(Sample(template));
        var created = await client.CreateAsync(rpt, request ?? new ReportRequestV2 { ExportAs = ExportTypes.CSV });
        Assert.That(created.Status, Is.EqualTo(ReportStateV2.Uploading));
        return created.Id;
    }

    // ---------------------------------------------------------------- the whole flow

    [Test]
    public async Task ExportAsync_RendersPushedArrowData_InSeveralSegments()
    {
        // One-row batches and a tiny segment size force each table into several segments.
        var options = new ReportV2ClientOptions
        {
            SegmentBytes = 1,
            Arrow = new ArrowWriteOptions { BatchRows = 1 },
            PollInterval = TimeSpan.FromMilliseconds(200),
            MaxWait = TimeSpan.FromMinutes(2)
        };
        using var client = _server.Client(options);
        using var rpt = File.OpenRead(Sample("the_dotnet_dataset_report.rpt"));
        using var output = new MemoryStream();

        var done = await client.ExportAsync(rpt, new ReportRequestV2 { ExportAs = ExportTypes.CSV },
            new ReportTables().Add("EMPLOYEE", TableData.From(Employees(extraRows: 3))), output);

        Assert.That(done.Status, Is.EqualTo(ReportStateV2.Completed));
        Assert.That(done.Backend, Is.EqualTo("RptEngine"));
        Assert.That(done.Tables.Single().TableName, Is.EqualTo("EMPLOYEE"));
        Assert.That(done.Tables.Single().Columns.Select(c => c.Type), Is.EqualTo(new[] { "System.Int32", "System.String" }));
        var csv = Encoding.UTF8.GetString(output.ToArray());
        Assert.That(csv, Does.Contain("ZZZ-PUSHED-SMITH").And.Contain("ZZZ-PUSHED-JONES").And.Contain("ZZZ-EXTRA-2"));
        Assert.That(await _server.Store.ListAsync(ReportStoreLayout.Prefix(DecodeId(done.Id))), Is.Empty, "ExportAsync deletes the report afterwards");
    }

    [Test]
    public async Task StepByStep_Pdf_WithStatusAtEachStep_AndARangedDownload()
    {
        using var client = _server.Client();
        string id = await CreateReport(request: new ReportRequestV2 { ExportAs = ExportTypes.PDF, TraceId = "e2e" });

        var upload = await client.UploadTableAsync(id, "EMPLOYEE", TableData.From(Employees()));
        Assert.That(upload.Rows, Is.EqualTo(2));
        Assert.That(upload.Segments, Is.EqualTo(1));

        var uploading = await client.GetStatusAsync(id);
        Assert.That(uploading.Status, Is.EqualTo(ReportStateV2.Uploading));
        Assert.That(uploading.Tables.Single().Bytes, Is.EqualTo(upload.Bytes));

        var submitted = await client.SubmitAsync(id);
        Assert.That(submitted.Status, Is.AnyOf(ReportStateV2.Pending, ReportStateV2.Processing, ReportStateV2.Completed));
        var done = await client.WaitForCompletionAsync(id);
        Assert.That(done.Format, Is.EqualTo("pdf"));
        Assert.That(done.MediaType, Is.EqualTo("application/pdf"));

        using var pdf = new MemoryStream();
        await client.DownloadAsync(id, pdf);
        Assert.That(pdf.Length, Is.EqualTo(done.OutputBytes));
        Assert.That(Encoding.ASCII.GetString(pdf.ToArray(), 0, 5), Is.EqualTo("%PDF-"));

        using var http = _server.Http();
        var ranged = new HttpRequestMessage(HttpMethod.Get, $"v2/reports/{Uri.EscapeDataString(id)}/output");
        ranged.Headers.Range = new RangeHeaderValue(1, 4);
        using var part = await http.SendAsync(ranged);
        Assert.That(part.StatusCode, Is.EqualTo(HttpStatusCode.PartialContent));
        Assert.That(await part.Content.ReadAsByteArrayAsync(), Is.EqualTo(pdf.ToArray().Skip(1).Take(4).ToArray()));
        Assert.That(part.Content.Headers.ContentRange!.ToString(), Is.EqualTo($"bytes 1-4/{pdf.Length}"));

        // The worker frees the uploaded tables once the output is stored.
        Assert.That(await _server.Store.ListAsync(ReportStoreLayout.TablesPrefix(DecodeId(id))), Is.Empty);

        await client.DeleteAsync(id);
        using var gone = await http.GetAsync($"v2/reports/{Uri.EscapeDataString(id)}");
        Assert.That(gone.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task ARawArrowStream_FromAnotherProducer_IsAccepted()
    {
        using var client = _server.Client();
        string id = await CreateReport();
        using var arrow = new MemoryStream(ArrowBytes(Employees()));
        await client.UploadTableAsync(id, "EMPLOYEE", TableData.FromArrowStream(arrow));
        await client.SubmitAsync(id);
        await client.WaitForCompletionAsync(id);
        using var csv = new MemoryStream();
        await client.DownloadAsync(id, csv);
        Assert.That(Encoding.UTF8.GetString(csv.ToArray()), Does.Contain("ZZZ-PUSHED-SMITH"));
    }

    // Roadmap 3.3 (#68): a report on two tables, rendered from one Arrow table per Crystal
    // table, joined by RptEngine with the template's links.
    [Test]
    public async Task ATwoTableReport_IsJoinedFromOneUploadPerTable()
    {
        string path = Path.GetFullPath("../../../../../../../majorsilence.crystal/tests/rpt-corpus/benbrahim777__BeforeTV.rpt", AppContext.BaseDirectory);
        const string missing = "needs a majorsilence.crystal checkout with its corpus downloaded, beside this one";
        // Skipped without it, except where CRYSTALCMD_REQUIRE_CORPUS says it must be there (CI fetches it).
        if (Environment.GetEnvironmentVariable("CRYSTALCMD_REQUIRE_CORPUS") == "true")
            Assert.That(File.Exists(path), Is.True, $"{missing}: {path}");
        Assume.That(File.Exists(path), Is.True, missing);

        var customer = new DataTable();
        customer.Columns.Add("Customer ID", typeof(int));
        customer.Columns.Add("Customer Name", typeof(string));
        customer.Rows.Add(1, "ZZZ-ALPHA-ZZZ");
        customer.Rows.Add(2, "ZZZ-BETA-ZZZ");
        customer.Rows.Add(3, "ZZZ-NO-ORDERS-ZZZ");
        var orders = new DataTable();
        orders.Columns.Add("Order ID", typeof(int));
        orders.Columns.Add("Customer ID", typeof(int));
        orders.Columns.Add("Order Amount", typeof(decimal));
        orders.Columns.Add("Order Date", typeof(DateTime));
        orders.Rows.Add(10, 1, 1234.5m, new DateTime(2024, 3, 1));
        orders.Rows.Add(11, 1, 2345.5m, new DateTime(2024, 3, 2));
        orders.Rows.Add(12, 2, 3456.5m, new DateTime(2024, 3, 3));

        using var client = _server.Client();
        using var rpt = File.OpenRead(path);
        using var output = new MemoryStream();
        var done = await client.ExportAsync(rpt, new ReportRequestV2 { ExportAs = ExportTypes.CSV, Backend = RenderBackend.Auto },
            new ReportTables().Add("Customer", TableData.From(customer)).Add("Orders", TableData.From(orders)), output);

        Assert.That(done.Backend, Is.EqualTo("RptEngine"), done.BackendReason);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n').Where(l => l.Contains("ZZZ-")).ToArray();
        Assert.That(lines, Has.Length.EqualTo(3), "one line per joined order; the customer with no orders has none");
        Assert.That(lines.Count(l => l.Contains("ZZZ-ALPHA-ZZZ")), Is.EqualTo(2));
    }

    // ---------------------------------------------------------------- refusals

    [Test]
    public async Task ABodyThatIsNotAnArrowStream_IsRefusedWhenItArrives()
    {
        string id = await CreateReport();
        using var http = _server.Http();

        using var text = await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE/segments/0",
            ArrowContent(Encoding.ASCII.GetBytes("EMPLOYEE_ID,LAST_NAME\n1,Smith\n")));
        Assert.That(text.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        using var fileFormat = await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE/segments/0",
            ArrowContent(Encoding.ASCII.GetBytes("ARROW1\0\0rest-of-file")));
        Assert.That(fileFormat.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await fileFormat.Content.ReadAsStringAsync(), Does.Contain("stream format"));

        var csv = new StringContent("a,b", Encoding.UTF8, "text/csv");
        using var wrongType = await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE/segments/0", csv);
        Assert.That(wrongType.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));

        Assert.That(await _server.Store.ListAsync(ReportStoreLayout.TablesPrefix(DecodeId(id))), Is.Empty, "nothing refused is stored");
    }

    [Test]
    public async Task AColumnTypeAReportCannotBind_IsRefusedNamingTheColumn()
    {
        string id = await CreateReport();
        var schema = new Schema.Builder().Field(f => f.Name("Tags").DataType(new ListType(Int32Type.Default))).Build();
        using var ms = new MemoryStream();
        using (var writer = new ArrowStreamWriter(ms, schema, leaveOpen: true))
        {
            writer.WriteStart();
            writer.WriteEnd();
        }
        using var http = _server.Http();
        using var response = await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/T/segments/0", ArrowContent(ms.ToArray()));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("Tags"));
    }

    [Test]
    public async Task ASkippedSegment_IsRefusedAtSubmit_NamingIt()
    {
        string id = await CreateReport();
        using var http = _server.Http();
        var bytes = ArrowBytes(Employees());
        (await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE/segments/0", ArrowContent(bytes))).EnsureSuccessStatusCode();
        (await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE/segments/2", ArrowContent(bytes))).EnsureSuccessStatusCode();

        using var submit = await http.PostAsync($"v2/reports/{Uri.EscapeDataString(id)}/submit", null);
        Assert.That(submit.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await submit.Content.ReadAsStringAsync(), Does.Contain("missing segment(s) 1"));

        // Starting the table again clears it.
        (await http.DeleteAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE")).EnsureSuccessStatusCode();
        (await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE/segments/0", ArrowContent(bytes))).EnsureSuccessStatusCode();
        using var again = await http.PostAsync($"v2/reports/{Uri.EscapeDataString(id)}/submit", null);
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), await again.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task SegmentsWithDifferentColumns_AreRefusedAtSubmit()
    {
        string id = await CreateReport();
        using var http = _server.Http();
        var other = new DataTable();
        other.Columns.Add("SOMETHING_ELSE", typeof(string));
        (await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE/segments/0", ArrowContent(ArrowBytes(Employees())))).EnsureSuccessStatusCode();
        (await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE/segments/1", ArrowContent(ArrowBytes(other)))).EnsureSuccessStatusCode();

        using var submit = await http.PostAsync($"v2/reports/{Uri.EscapeDataString(id)}/submit", null);
        Assert.That(submit.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await submit.Content.ReadAsStringAsync(), Does.Contain("different columns"));
    }

    [Test]
    public async Task AfterSubmit_TablesAreFrozen_AndASecondSubmitIsRefused()
    {
        using var client = _server.Client();
        string id = await CreateReport();
        await client.UploadTableAsync(id, "EMPLOYEE", TableData.From(Employees()));
        await client.SubmitAsync(id);

        using var http = _server.Http();
        using var late = await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/EMPLOYEE/segments/1", ArrowContent(ArrowBytes(Employees())));
        Assert.That(late.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        using var twice = await http.PostAsync($"v2/reports/{Uri.EscapeDataString(id)}/submit", null);
        Assert.That(twice.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        await client.WaitForCompletionAsync(id);
    }

    [Test]
    public async Task OutputBeforeItIsRendered_IsAConflictCarryingTheStatus()
    {
        string id = await CreateReport();
        using var http = _server.Http();
        using var response = await http.GetAsync($"v2/reports/{Uri.EscapeDataString(id)}/output");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        var status = JsonConvert.DeserializeObject<ReportStatusV2>(await response.Content.ReadAsStringAsync());
        Assert.That(status!.Status, Is.EqualTo(ReportStateV2.Uploading));
    }

    [Test]
    public async Task AnUnknownOrForgedHandle_IsNotFound_AndAnUnauthenticatedCallerIsRefused()
    {
        string id = await CreateReport();
        using var http = _server.Http();
        using var unknown = await http.GetAsync($"v2/reports/{Guid.NewGuid()}");
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using var traversal = await http.GetAsync("v2/reports/..%2F..%2Fetc");
        Assert.That(traversal.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        using var anonymous = _server.Http("someone-else", "wrong");
        using var refused = await anonymous.GetAsync($"v2/reports/{Uri.EscapeDataString(id)}");
        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task AnExplicitBackendThatCannotServeTheRequest_IsRefusedAtSubmit()
    {
        using var client = _server.Client();
        string id = await CreateReport(request: new ReportRequestV2 { ExportAs = ExportTypes.WordDoc, Backend = RenderBackend.RptEngine });
        await client.UploadTableAsync(id, "EMPLOYEE", TableData.From(Employees()));
        var ex = await Assert.ThrowsAsync<CrystalCmdException>(() => client.SubmitAsync(id));
        Assert.That(ex!.Message, Does.Contain("400").And.Contain("WordDoc"));
    }

    // ---------------------------------------------------------------- v1, kept and marked

    [Test]
    public async Task TheV1Endpoints_StillAnswer_AndSayTheyAreDeprecated()
    {
        using var http = _server.Http();
        using var response = await http.GetAsync("export/poll");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "no id: answered as before");
        Assert.That(response.Headers.GetValues("Deprecation").Single(), Is.EqualTo("true"));
        Assert.That(response.Headers.GetValues("Link").Single(), Does.Contain("</v2/reports>").And.Contain("successor-version"));
    }

    // ---------------------------------------------------------------- cleanup

    [Test]
    public async Task Cleanup_RemovesReportsUntouchedForTheRetention_AndKeepsTheRest()
    {
        string oldId = Guid.NewGuid().ToString(), newId = Guid.NewGuid().ToString();
        await _server.Store.UploadAsync(ReportStoreLayout.TemplateKey(oldId), new MemoryStream(new byte[] { 1 }));
        await _server.Store.UploadAsync(ReportStoreLayout.TemplateKey(newId), new MemoryStream(new byte[] { 1 }));
        File.SetLastWriteTimeUtc(Path.Combine(_server.Store.Root, ReportStoreLayout.TemplateKey(oldId)), DateTime.UtcNow.AddDays(-3));

        var queue = new WorkQueue(new WorkQueueSqlDefs(SqlType.Sqlite), SqlType.Sqlite, _server.QueueConnection, "");
        var cleanup = new Majorsilence.CrystalCmd.Server.ReportStoreCleanup(_server.Store, queue, TimeSpan.FromHours(24),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await cleanup.RunAsync(CancellationToken.None);

        Assert.That(await _server.Store.GetInfoAsync(ReportStoreLayout.TemplateKey(oldId)), Is.Null);
        Assert.That(await _server.Store.GetInfoAsync(ReportStoreLayout.TemplateKey(newId)), Is.Not.Null);
    }

    /// <summary>A handle is the id itself when no signing key is configured, as in these tests.</summary>
    private static string DecodeId(string handle) => handle.Split(':')[0];
}
