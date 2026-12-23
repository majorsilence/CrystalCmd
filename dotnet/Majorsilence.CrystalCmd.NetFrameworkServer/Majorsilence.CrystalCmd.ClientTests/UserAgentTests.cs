using Majorsilence.CrystalCmd.Client;
using Majorsilence.CrystalCmd.Common;
using NUnit.Framework;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable CS0618 // the v1 clients are obsolete, and still used

// Outside Majorsilence.CrystalCmd.ClientTests on purpose: that namespace's [SetUpFixture] starts a
// server and workers, and these tests need neither.
namespace Majorsilence.CrystalCmd.ClientUnitTests
{
    // The clients used to add their User-Agent to the caller's HttpClient, once more on every
    // call, so on a shared one the header grew until something refused it for its size.
    [TestFixture]
    public class UserAgentTests
    {
        private const string Url = "http://127.0.0.1:1";
        private const string UserAgent = "report-tests/1.0 (a comment) Other/2.0";
        private const int Calls = 3;

        private static IEnumerable<TestCaseData> Reports()
        {
            yield return new TestCaseData(new Report(Url, UserAgent, bearerToken: "token")).SetArgDisplayNames(nameof(Report));
            yield return new TestCaseData(new ReportWithPolling(Url, UserAgent, bearerToken: "token")).SetArgDisplayNames(nameof(ReportWithPolling));
            yield return new TestCaseData(new ReportWithRetry(Url, UserAgent, bearerToken: "token")).SetArgDisplayNames(nameof(ReportWithRetry));
            yield return new TestCaseData(new ReportWithRetryPolling(Url, UserAgent, bearerToken: "token")).SetArgDisplayNames(nameof(ReportWithRetryPolling));
        }

        [TestCaseSource(nameof(Reports))]
        public async Task SeveralReportsOnOneHttpClient_SendTheSameSingleUserAgent(IReport report)
        {
            var server = new FakeServer();
            using (var http = new HttpClient(server))
            {
                for (int i = 0; i < Calls; i++)
                    await Generate(report, http);

                Assert.That(http.DefaultRequestHeaders, Is.Empty);
            }

            // An upload and a poll for each call.
            Assert.That(server.UserAgents, Is.EqualTo(Enumerable.Repeat(UserAgent, Calls * 2)));
        }

        [Test]
        public async Task EveryPollOfOneReport_SendsTheUserAgent()
        {
            var server = new FakeServer(unfinishedPolls: 1);
            using (var http = new HttpClient(server))
            {
                await Generate(new Report(Url, UserAgent, bearerToken: "token"), http);

                Assert.That(http.DefaultRequestHeaders, Is.Empty);
            }

            Assert.That(server.UserAgents, Is.EqualTo(new[] { UserAgent, UserAgent, UserAgent }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task SeveralAnalysesOnOneHttpClient_SendTheSameSingleUserAgent(bool polling)
        {
            var server = new FakeServer();
            using (var http = new HttpClient(server))
            {
                for (int i = 0; i < Calls; i++)
                    await Analyze(http, polling);

                Assert.That(http.DefaultRequestHeaders, Is.Empty);
            }

            Assert.That(server.UserAgents, Is.EqualTo(Enumerable.Repeat(UserAgent, polling ? Calls * 2 : Calls)));
        }

        [Test]
        public async Task TheCallersOwnDefaultHeaders_AreLeftAsTheyWere()
        {
            var server = new FakeServer();
            using (var http = new HttpClient(server))
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("caller/3.0");
                http.DefaultRequestHeaders.Add("X-Caller", "kept");
                var before = http.DefaultRequestHeaders.ToString();

                await Generate(new Report(Url, UserAgent, bearerToken: "token"), http);
                await Analyze(http, polling: true);

                Assert.That(http.DefaultRequestHeaders.ToString(), Is.EqualTo(before));
            }

            // A request's own header takes the place of the default one; the two are not joined.
            Assert.That(server.UserAgents, Is.EqualTo(Enumerable.Repeat(UserAgent, 4)));
        }

        private static async Task Generate(IReport report, HttpClient http)
        {
            using (var template = new MemoryStream(new byte[] { 1, 2, 3 }))
            using (var output = await report.GenerateAsync(new Data(), template, http))
            {
                Assert.That(output, Is.Not.Null);
            }
        }

        private static async Task Analyze(HttpClient http, bool polling)
        {
            using (var template = new MemoryStream(new byte[] { 1, 2, 3 }))
            {
                var analyzer = new ReportAnalyzer(template, http, "token", Url, UserAgent);
                Assert.That(await analyzer.FullAnalysis(CancellationToken.None, polling), Is.Not.Null);
            }
        }

        // Answers every upload, and every poll but the first few, with an analysis: the report
        // clients take any upload answer as the id to poll for, and any poll answer as the output.
        private sealed class FakeServer : HttpMessageHandler
        {
            private const string Analysis = "{\"Parameters\":[],\"DataTables\":[],\"SubReports\":[],\"ReportObjects\":[]}";
            private int _unfinishedPolls;

            public FakeServer(int unfinishedPolls = 0)
            {
                _unfinishedPolls = unfinishedPolls;
            }

            /// <summary>The User-Agent of each request, with the HttpClient's defaults applied.</summary>
            public List<string> UserAgents { get; } = new List<string>();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                UserAgents.Add(request.Headers.UserAgent.ToString());

                var unfinished = request.Method == HttpMethod.Get && _unfinishedPolls-- > 0;
                return Task.FromResult(new HttpResponseMessage(unfinished ? HttpStatusCode.Accepted : HttpStatusCode.OK)
                {
                    Content = new StringContent(Analysis)
                });
            }
        }
    }
}
