/**
 * How the synchronous endpoints, /export and /analyzer, wait for the worker: they check the
 * queue until the item is done or the wait is over. An item not done by then is a timeout
 * (504), and the caller is pointed at the endpoint's poll flow. Mirrors the C# SynchronousWait.
 */
public final class SynchronousWait {

    private static final long CHECK_INTERVAL_MS = 500;

    private SynchronousWait() {
    }

    /**
     * The item as last seen. Its status is still pending or processing only when the wait ran
     * out (see isUnfinished).
     */
    public static WorkQueue.GetResult forResult(WorkQueue queue, String id) throws Exception {
        long waitNanos = Config.synchronousWaitSeconds() * 1_000_000_000L;
        long start = System.nanoTime();
        while (true) {
            WorkQueue.GetResult result = queue.get(id);
            if (!isUnfinished(result.status) || System.nanoTime() - start >= waitNanos) {
                return result;
            }
            Thread.sleep(CHECK_INTERVAL_MS);
        }
    }

    public static boolean isUnfinished(WorkItemStatus status) {
        return status == WorkItemStatus.Pending || status == WorkItemStatus.Processing;
    }

    /**
     * @param what         what was asked for, as the subject of the sentence: "The analysis"
     * @param pollEndpoint the endpoint whose caller decides how long to wait
     */
    public static String timeoutMessage(String what, String pollEndpoint) {
        int seconds = Config.synchronousWaitSeconds();
        return what + " was not finished within " + seconds + " second" + (seconds == 1 ? "" : "s") + ". "
                + "Use " + pollEndpoint + " for one that takes longer: POST the same request there, then GET it "
                + "with the returned id until the result is ready. "
                + "See https://github.com/majorsilence/CrystalCmd/wiki/Polled-report-generation-(export-poll).";
    }
}
