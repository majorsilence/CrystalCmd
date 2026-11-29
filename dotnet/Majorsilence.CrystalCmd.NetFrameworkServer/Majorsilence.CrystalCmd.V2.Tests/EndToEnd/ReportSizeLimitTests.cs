using System.Data;
using System.Net;
using System.Net.Http.Headers;
using Majorsilence.CrystalCmd.Common.V2;
using Majorsilence.CrystalCmd.WorkQueues.V2;

namespace Majorsilence.CrystalCmd.V2.Tests.EndToEnd;

/// <summary>
/// <c>Storage:MaxReportBytes</c> is enforced while segments are uploaded, so a report that is
/// never submitted cannot fill the store.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ReportSizeLimitTests
{
    private V2Server _server = null!;
    private byte[] _segment = null!;
    private long _limit;

    [OneTimeSetUp]
    public void Start()
    {
        var table = new DataTable();
        table.Columns.Add("TEXT", typeof(string));
        for (int i = 0; i < 100; i++) table.Rows.Add(new string('x', 100));
        using var ms = new MemoryStream();
        ArrowTableWriter.WriteAsync(table, ms).GetAwaiter().GetResult();
        _segment = ms.ToArray();
        // Room for two segments and a half.
        _limit = _segment.Length * 5L / 2;
        _server = new V2Server(("Storage__MaxReportBytes", _limit.ToString()));
    }

    [OneTimeTearDown]
    public async Task Stop() => await _server.DisposeAsync();

    private async Task<string> CreateReport()
    {
        using var client = _server.Client();
        using var rpt = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "thereport.rpt"));
        return (await client.CreateAsync(rpt, new ReportRequestV2())).Id;
    }

    private async Task<HttpStatusCode> Put(HttpClient http, string id, int segment, bool declareLength = true, string table = "T")
    {
        HttpContent content = declareLength ? new ByteArrayContent(_segment) : new UndeclaredLengthContent(_segment);
        content.Headers.ContentType = new MediaTypeHeaderValue(ReportsV2Api.ArrowStreamMediaType);
        using var response = await http.PutAsync($"v2/reports/{Uri.EscapeDataString(id)}/tables/{table}/segments/{segment}", content);
        return response.StatusCode;
    }

    private async Task<long> StoredBytes(string id) =>
        (await _server.Store.ListAsync(ReportStoreLayout.TablesPrefix(id.Split(':')[0])))
            .Where(i => i.Key.EndsWith(".arrow")).Sum(i => i.Size);

    [TestCase(true)]
    [TestCase(false)]
    public async Task ASegmentPastTheReportsLimit_IsRefused_AndNotStored(bool declareLength)
    {
        string id = await CreateReport();
        using var http = _server.Http();

        Assert.That(await Put(http, id, 0, declareLength), Is.EqualTo(HttpStatusCode.Created));
        Assert.That(await Put(http, id, 1, declareLength), Is.EqualTo(HttpStatusCode.Created));
        Assert.That(await Put(http, id, 2, declareLength), Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
        Assert.That(await Put(http, id, 0, declareLength, table: "Other"), Is.EqualTo(HttpStatusCode.RequestEntityTooLarge),
            "the limit is for all of the report's tables");
        Assert.That(await StoredBytes(id), Is.EqualTo(2L * _segment.Length));
    }

    [Test]
    public async Task ReplacingASegment_DoesNotCountItTwice()
    {
        string id = await CreateReport();
        using var http = _server.Http();
        await Put(http, id, 0);
        await Put(http, id, 1);

        Assert.That(await Put(http, id, 1), Is.EqualTo(HttpStatusCode.Created));
        Assert.That(await StoredBytes(id), Is.EqualTo(2L * _segment.Length));
    }

    [Test]
    public async Task UploadsSideBySide_NeverLeaveMoreThanTheLimitStored()
    {
        string id = await CreateReport();
        using var http = _server.Http();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(n => Put(http, id, n)));

        Assert.That(results, Has.All.AnyOf(HttpStatusCode.Created, HttpStatusCode.RequestEntityTooLarge));
        Assert.That(await StoredBytes(id), Is.LessThanOrEqualTo(_limit));
    }

    /// <summary>A chunked body: the server cannot know its size before reading it.</summary>
    private sealed class UndeclaredLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
