using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace Majorsilence.CrystalCmd.Client
{
    /// <summary>
    /// Will gracefully retry on http errors when polling for a report.
    /// </summary>
    [System.Obsolete("Calls the v1 /export endpoints, which send tables as CSV in one request. Use ReportV2Client (/v2/reports) for tables of any size.")]
    public class ReportWithRetry : Report
    {
        [Obsolete("Use the constructor that takes a bearer token.")]
        public ReportWithRetry(string serverUrl = "https://c.majorsilence.com",
    string userAgent = "Majorsilence.CrystalCmd.Client/1.0.0 Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:83.0) Gecko/20100101 Firefox/83.0",
    string username = "", string password = "") : base(serverUrl, userAgent, username, password)
        {
        }

        public ReportWithRetry(string serverUrl = "https://c.majorsilence.com",
           string userAgent = "Majorsilence.CrystalCmd.Client/1.0.0 Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:83.0) Gecko/20100101 Firefox/83.0",
           string bearerToken = "") : base(serverUrl, userAgent, bearerToken)
        {
        }

        public new Stream Generate(Common.Data reportData, Stream report)
        {
            byte[] template = ReadTemplate(report);
            try
            {
                return base.Generate(reportData, new MemoryStream(template));
            }
            catch (HttpRequestException ex) when (MayPass(ex))
            {
                return base.Generate(reportData, new MemoryStream(template));
            }
        }

        public new Stream Generate(Common.Data reportData, Stream report, HttpClient httpClient)
        {
            byte[] template = ReadTemplate(report);
            try
            {
                return base.Generate(reportData, new MemoryStream(template), httpClient);
            }
            catch (HttpRequestException ex) when (MayPass(ex))
            {
                return base.Generate(reportData, new MemoryStream(template), httpClient);
            }
        }

        public new async Task<Stream> GenerateAsync(Common.Data reportData, Stream report,
            System.Threading.CancellationToken cancellationToken = default(System.Threading.CancellationToken))
        {
            byte[] template = await ReadTemplateAsync(report, cancellationToken);
            return await TryAsync(async () =>
            {
                return await base.GenerateAsync(reportData, new MemoryStream(template), cancellationToken);
            }, 3);
        }

        public new async Task<Stream> GenerateAsync(Common.Data reportData, Stream report, HttpClient httpClient,
            System.Threading.CancellationToken cancellationToken = default(System.Threading.CancellationToken))
        {
            byte[] template = await ReadTemplateAsync(report, cancellationToken);
            return await TryAsync(async () =>
             {
                 return await base.GenerateAsync(reportData, new MemoryStream(template), httpClient, cancellationToken);
             }, 3);
        }

        /// <summary>
        /// Runs an action up to <paramref name="timesToRetry"/> times, waiting a second longer
        /// before each new try. A request the server refuses (a 4xx other than 408 and 429)
        /// fails at once with the server's message, as trying it again cannot help. When every
        /// try fails, the <see cref="AggregateException"/> has each one's error.
        /// </summary>
        public async Task<T> TryAsync<T>(Func<Task<T>> actionToTry, int timesToRetry)
        {
            var errors = new List<HttpRequestException>();

            for (var time = 0; time < timesToRetry; time++)
            {
                if (time > 0)
                {
                    await Wait(TimeSpan.FromSeconds(time));
                }
                try
                {
                    return await actionToTry();
                }
                catch (HttpRequestException ex) when (MayPass(ex))
                {
                    errors.Add(ex);
                }
            }

            throw new AggregateException(errors);
        }

        /// <summary>The wait between tries; a test replaces it.</summary>
        internal Func<TimeSpan, Task> Wait { get; set; } = Task.Delay;

        // Whether the same request may succeed later: not when the server answered that the
        // request itself is wrong. 408 is a timeout and 429 asks the caller to slow down.
        private static bool MayPass(HttpRequestException ex)
        {
            int? status = StatusCodeOf(ex);
            return status == null || status < 400 || status > 499 || status == 408 || status == 429;
        }

        // Each try sends the whole template, so it is read once and every try gets a stream of
        // its own: the caller's is at its end after the first, and may not be able to seek back.
        private static byte[] ReadTemplate(Stream report)
        {
            using (var ms = new MemoryStream())
            {
                report.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static async Task<byte[]> ReadTemplateAsync(Stream report, System.Threading.CancellationToken cancellationToken)
        {
            using (var ms = new MemoryStream())
            {
                await report.CopyToAsync(ms, 81920, cancellationToken);
                return ms.ToArray();
            }
        }

    }
}
