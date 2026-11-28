using Majorsilence.CrystalCmd.Storage;
using Majorsilence.CrystalCmd.WorkQueues;
using Majorsilence.CrystalCmd.WorkQueues.V2;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Majorsilence.CrystalCmd.Server
{
    /// <summary>
    /// Removes v2 reports from the file store once nothing has been written to them for the
    /// retention period (<c>Storage:RetentionHours</c>, 24 by default), unless the queue
    /// still has them pending or rendering. Every API instance runs it; deleting what
    /// another instance already deleted is harmless. On S3, a bucket lifecycle rule on the
    /// <c>reports/</c> prefix (with one aborting incomplete multipart uploads) is a good
    /// second line.
    /// </summary>
    internal sealed class ReportStoreCleanup
    {
        public const int DefaultRetentionHours = 24;

        private readonly IFileStore _store;
        private readonly WorkQueue _queue;
        private readonly TimeSpan _retention;
        private readonly ILogger _logger;

        public ReportStoreCleanup(IFileStore store, WorkQueue queue, TimeSpan retention, ILogger logger)
        {
            _store = store;
            _queue = queue;
            _retention = retention;
            _logger = logger;
        }

        public async Task<int> RunAsync(CancellationToken ct)
        {
            var cutoff = DateTime.UtcNow - _retention;
            var items = await _store.ListAsync(ReportStoreLayout.Root, ct);
            var reports = items
                .Select(i => (Item: i, Parts: i.Key.Split('/')))
                .Where(x => x.Parts.Length >= 3)
                .GroupBy(x => x.Parts[1], x => x.Item);

            int removed = 0;
            foreach (var report in reports)
            {
                ct.ThrowIfCancellationRequested();
                if (report.Max(i => i.LastModifiedUtc) >= cutoff) continue;
                string id;
                try { id = ReportStoreLayout.CheckId(report.Key); }
                catch (ArgumentException) { continue; }

                var (_, status, _) = await _queue.Get(id);
                if (status == WorkItemStatus.Pending || status == WorkItemStatus.Processing) continue;

                await _store.DeletePrefixAsync(ReportStoreLayout.Prefix(id), ct);
                removed++;
            }
            if (removed > 0)
                _logger.LogInformation("Removed {Count} expired v2 report(s) from the file store", removed);
            return removed;
        }
    }
}
