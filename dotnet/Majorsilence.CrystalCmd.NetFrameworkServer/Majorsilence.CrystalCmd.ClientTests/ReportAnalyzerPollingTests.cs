using Majorsilence.CrystalCmd.Client;
using NUnit.Framework;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

// Outside Majorsilence.CrystalCmd.ClientTests on purpose: that namespace's [SetUpFixture] starts a
// server and workers, and these tests need neither.
namespace Majorsilence.CrystalCmd.ClientUnitTests
{
    // Analyze ignored enablePolling, and FullAnalysis uploaded to the endpoint that answers with
    // the analysis itself, then polled with that analysis as the id.
    [TestFixture]
    public class ReportAnalyzerPollingTests
    {
        private static readonly string[] Polled = { "POST /analyzer/poll", "GET /analyzer/poll" };
        private static readonly string[] Direct = { "POST /analyzer" };

        [TestCase(true)]
        [TestCase(false)]
        public async Task Analyze_PollsWhenAsked(bool polling)
        {
            var server = new FakeServer();
            using (var http = new HttpClient(server))
            using (var template = new MemoryStream(new byte[] { 1, 2, 3 }))
            {
                var analysis = await Analyzer(template, http).Analyze(CancellationToken.None, polling);
                Assert.That(analysis.DataTables.Single().DataTableName, Is.EqualTo("Employee"));
            }

            Assert.That(server.Requests, Is.EqualTo(polling ? Polled : Direct));
        }

        [TestCase(true)]
        [TestCase(false)]
        public async Task FullAnalysis_PollsWhenAsked(bool polling)
        {
            var server = new FakeServer();
            using (var http = new HttpClient(server))
            using (var template = new MemoryStream(new byte[] { 1, 2, 3 }))
            {
                var analysis = await Analyzer(template, http).FullAnalysis(CancellationToken.None, polling);
                Assert.That(analysis.DataTables.Single().DataTableName, Is.EqualTo("Employee"));
            }

            Assert.That(server.Requests, Is.EqualTo(polling ? Polled : Direct));
        }

        [Test]
        public async Task WithoutBeingAsked_NeitherPolls()
        {
            var server = new FakeServer();
            using (var http = new HttpClient(server))
            {
                using (var template = new MemoryStream(new byte[] { 1, 2, 3 }))
                    await Analyzer(template, http).Analyze();
                using (var template = new MemoryStream(new byte[] { 1, 2, 3 }))
                    await Analyzer(template, http).FullAnalysis();
            }

            Assert.That(server.Requests, Is.EqualTo(Direct.Concat(Direct)));
        }

        private static ReportAnalyzer Analyzer(Stream template, HttpClient http) =>
            new ReportAnalyzer(template, http, bearerToken: "token", serverUrl: "http://127.0.0.1:1");

        // Answers as the server does: /analyzer with the analysis, /analyzer/poll with an id, and a
        // poll with the analysis for that id alone.
        private sealed class FakeServer : HttpMessageHandler
        {
            private const string Id = "an-id:signature";
            private const string Analysis = "{\"Parameters\":[],\"DataTables\":[{\"DataTableName\":\"Employee\",\"ColumnNames\":[\"Id\"]}],\"SubReports\":[],\"ReportObjects\":[]}";

            /// <summary>The method and path of each request.</summary>
            public List<string> Requests { get; } = new List<string>();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var asked = $"{request.Method} {request.RequestUri!.AbsolutePath}";
                Requests.Add(asked);

                string? answer = null;
                if (asked == "POST /analyzer")
                    answer = Analysis;
                else if (asked == "POST /analyzer/poll")
                    answer = Id;
                else if (asked == "GET /analyzer/poll" && request.Headers.GetValues("id").Single() == Id)
                    answer = Analysis;

                return Task.FromResult(new HttpResponseMessage(answer == null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
                {
                    Content = new StringContent(answer ?? "")
                });
            }
        }
    }
}
