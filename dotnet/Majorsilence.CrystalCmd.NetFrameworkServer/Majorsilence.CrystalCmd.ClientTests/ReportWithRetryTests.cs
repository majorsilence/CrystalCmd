using Majorsilence.CrystalCmd.Client;
using Majorsilence.CrystalCmd.Common;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

#pragma warning disable CS0618 // the v1 clients are obsolete, and still used

// Outside Majorsilence.CrystalCmd.ClientTests on purpose: that namespace's [SetUpFixture] starts a
// server and workers, and these tests need neither.
namespace Majorsilence.CrystalCmd.ClientUnitTests
{
    [TestFixture]
    public class ReportWithRetryTests
    {
        private static readonly byte[] Template = Encoding.ASCII.GetBytes("a template");

        private static ReportWithRetry Client(List<TimeSpan> waits, bool polling = false)
        {
            var client = polling
                ? new ReportWithRetryPolling("http://127.0.0.1:1", bearerToken: "token")
                : new ReportWithRetry("http://127.0.0.1:1", bearerToken: "token");
            client.Wait = time => { waits.Add(time); return Task.CompletedTask; };
            return client;
        }

        // The first upload used to leave the template at its end, so the second sent none and
        // the server answered that it could not be parsed.
        [TestCase(false, true)]
        [TestCase(false, false)]
        [TestCase(true, false)]
        public async Task ARetry_SendsTheWholeTemplateAgain(bool polling, bool seekable)
        {
            var server = new FakeServer(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
            var waits = new List<TimeSpan>();
            using (var http = new HttpClient(server))
            using (var template = seekable ? new MemoryStream(Template) : new ForwardOnlyStream(Template))
            using (var output = await Client(waits, polling).GenerateAsync(new Data(), template, http))
            {
                Assert.That(output, Is.Not.Null);
            }

            Assert.That(server.Templates, Is.EqualTo(new[] { "a template", "a template" }));
            Assert.That(waits, Is.EqualTo(new[] { TimeSpan.FromSeconds(1) }));
        }

        [Test]
        public void TheBlockingCall_SendsTheWholeTemplateAgain()
        {
            var server = new FakeServer(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
            using (var http = new HttpClient(server))
            using (var template = new ForwardOnlyStream(Template))
            using (var output = Client(new List<TimeSpan>()).Generate(new Data(), template, http))
            {
                Assert.That(output, Is.Not.Null);
            }

            Assert.That(server.Templates, Is.EqualTo(new[] { "a template", "a template" }));
        }

        // The server's reasons are what tells the caller to change the request, and asking
        // again would not change the answer.
        [TestCase(HttpStatusCode.BadRequest)]
        [TestCase(HttpStatusCode.Unauthorized)]
        [TestCase(HttpStatusCode.RequestEntityTooLarge)]
        public async Task ARefusedRequest_IsNotSentAgain_AndGivesTheServersReason(HttpStatusCode refusal)
        {
            var server = new FakeServer(refusal, HttpStatusCode.OK);
            var waits = new List<TimeSpan>();
            using (var http = new HttpClient(server))
            {
                var ex = await Assert.ThrowsAsync<HttpRequestException>(() => Client(waits).GenerateAsync(new Data(), new MemoryStream(Template), http));

                Assert.That(ex!.Message, Is.EqualTo("the server's reason"));
                Assert.That(ex.Data["StatusCode"], Is.EqualTo((int)refusal));
#if NET6_0_OR_GREATER
                Assert.That(ex.StatusCode, Is.EqualTo(refusal));
#endif
            }

            Assert.That(server.Templates, Has.Count.EqualTo(1));
            Assert.That(waits, Is.Empty);
        }

        [Test]
        public void TheBlockingCall_DoesNotSendARefusedRequestAgain()
        {
            var server = new FakeServer(HttpStatusCode.BadRequest, HttpStatusCode.OK);
            using (var http = new HttpClient(server))
            {
                var ex = Assert.Throws<HttpRequestException>(() => Client(new List<TimeSpan>()).Generate(new Data(), new MemoryStream(Template), http));
                Assert.That(ex!.Message, Is.EqualTo("the server's reason"));
            }

            Assert.That(server.Templates, Has.Count.EqualTo(1));
        }

        [TestCase(408)]
        [TestCase(429)]
        [TestCase(500)]
        public async Task AnAnswerThatMayChange_IsAskedForAgain(int status)
        {
            var server = new FakeServer((HttpStatusCode)status, HttpStatusCode.OK);
            using (var http = new HttpClient(server))
            using (var output = await Client(new List<TimeSpan>()).GenerateAsync(new Data(), new MemoryStream(Template), http))
            {
                Assert.That(output, Is.Not.Null);
            }

            Assert.That(server.Templates, Has.Count.EqualTo(2));
        }

        [Test]
        public async Task WhenEveryTryFails_EachErrorIsGiven_WithNoWaitAfterTheLast()
        {
            var server = new FakeServer(HttpStatusCode.ServiceUnavailable);
            var waits = new List<TimeSpan>();
            using (var http = new HttpClient(server))
            {
                var ex = await Assert.ThrowsAsync<AggregateException>(() => Client(waits).GenerateAsync(new Data(), new MemoryStream(Template), http));

                Assert.That(ex!.InnerExceptions.Select(e => e.Message), Is.EqualTo(new[] { "the server's reason", "the server's reason", "the server's reason" }));
            }

            Assert.That(server.Templates, Is.EqualTo(new[] { "a template", "a template", "a template" }));
            Assert.That(waits, Is.EqualTo(new[] { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2) }));
        }

        // Answers each upload with the next status, repeating the last, and any poll with a report.
        private sealed class FakeServer : HttpMessageHandler
        {
            private readonly HttpStatusCode[] _answers;

            public FakeServer(params HttpStatusCode[] answers)
            {
                _answers = answers;
            }

            /// <summary>The template each upload carried.</summary>
            public List<string> Templates { get; } = new List<string>();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.Method != HttpMethod.Post)
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[] { 0x25, 0x50, 0x44, 0x46 }) };

                using (var body = new MemoryStream(await request.Content!.ReadAsByteArrayAsync()))
                using (var gzip = new GZipStream(body, CompressionMode.Decompress))
                using (var json = new StreamReader(gzip, Encoding.UTF8))
                {
                    var sent = JObject.Parse(await json.ReadToEndAsync());
                    Templates.Add(Encoding.ASCII.GetString(Convert.FromBase64String((string)sent["Template"]!)));
                }

                var status = _answers[Math.Min(Templates.Count, _answers.Length) - 1];
                return new HttpResponseMessage(status) { Content = new StringContent(status == HttpStatusCode.OK ? "poll-id" : "the server's reason") };
            }
        }

        // As a template arrives from a request or a download: it can be read once.
        private sealed class ForwardOnlyStream : MemoryStream
        {
            public ForwardOnlyStream(byte[] content) : base(content, writable: false)
            {
            }

            public override bool CanSeek => false;
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
        }
    }
}
