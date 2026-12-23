using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.Extensions.Configuration;
using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Majorsilence.CrystalCmd.Server
{
    /// <summary>
    /// How the synchronous endpoints, <c>/analyzer</c> and <c>/export</c>, wait for a worker:
    /// they check the queue until the item is done or the wait is over. An item not done by
    /// then is a timeout (504), and the caller is pointed at the endpoint's poll flow.
    /// </summary>
    internal static class SynchronousWait
    {
        /// <summary>How long a synchronous request waits, in whole seconds.</summary>
        public const string SecondsSetting = "Limits:SynchronousWaitSeconds";
        public const int DefaultSeconds = 30;

        private static readonly TimeSpan CheckInterval = TimeSpan.FromMilliseconds(500);

        public static int Seconds(IConfiguration configuration) =>
            configuration.GetValue<int?>(SecondsSetting) ?? DefaultSeconds;

        /// <summary>
        /// The item as last seen. Its status is still pending or processing only when the
        /// wait ran out (<see cref="IsUnfinished"/>).
        /// </summary>
        public static async Task<(GeneratedReportPoco Report, WorkItemStatus Status, string ErrorMessage)> ForResult(
            WorkQueue queue, string id, IConfiguration configuration)
        {
            var wait = TimeSpan.FromSeconds(Seconds(configuration));
            var waited = Stopwatch.StartNew();
            while (true)
            {
                var result = await queue.Get(id);
                if (!IsUnfinished(result.Status) || waited.Elapsed >= wait)
                    return result;
                await Task.Delay(CheckInterval);
            }
        }

        public static bool IsUnfinished(WorkItemStatus status) =>
            status == WorkItemStatus.Pending || status == WorkItemStatus.Processing;

        /// <param name="what">What was asked for, as the subject of the sentence: "The analysis".</param>
        /// <param name="pollEndpoint">The endpoint whose caller decides how long to wait.</param>
        public static string TimeoutMessage(string what, string pollEndpoint, IConfiguration configuration)
        {
            int seconds = Seconds(configuration);
            return $"{what} was not finished within {seconds} second{(seconds == 1 ? "" : "s")}. " +
                   $"Use {pollEndpoint} for one that takes longer: POST the same request there, then GET it " +
                   "with the returned id until the result is ready. " +
                   "See https://github.com/majorsilence/CrystalCmd/wiki/Polled-report-generation-(export-poll).";
        }
    }
}
