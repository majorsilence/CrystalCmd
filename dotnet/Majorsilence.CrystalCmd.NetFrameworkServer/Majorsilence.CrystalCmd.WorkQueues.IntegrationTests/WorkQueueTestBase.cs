namespace Majorsilence.CrystalCmd.WorkQueues.IntegrationTests;

/// <summary>
/// Shared test logic run against both SQL Server and PostgreSQL.
/// Subclasses supply the database-specific WorkQueue factory.
/// </summary>
public abstract class WorkQueueTestBase
{
    // Each test gets its own channel so rows from parallel tests don't interfere.
    protected string Channel { get; private set; } = string.Empty;

    protected abstract WorkQueue CreateQueue(string channel, int leaseMinutes, TimeSpan? leaseDuration = null, TimeSpan? heartbeat = null);

    protected WorkQueue CreateQueue(string channel) => CreateQueue(channel, WorkQueue.DefaultLeaseMinutes);

    [SetUp]
    public async Task SetUpTest()
    {
        Channel = Guid.NewGuid().ToString("N")[..20];
        // Migrate is idempotent; safe to call per-test.
        await CreateQueue(Channel).Migrate();
    }

    // -------------------------------------------------------------------------
    // Schema
    // -------------------------------------------------------------------------

    [Test]
    public async Task Migrate_CreatesSchema_Idempotent()
    {
        // Running twice must not throw.
        var queue = CreateQueue(Channel);
        await queue.Migrate();
        await queue.Migrate();
        Assert.Pass("No exception on repeated Migrate()");
    }

    // -------------------------------------------------------------------------
    // Basic enqueue / dequeue
    // -------------------------------------------------------------------------

    [Test]
    public async Task Enqueue_And_Dequeue_RoundTrip()
    {
        var queue = CreateQueue(Channel);
        var itemId = Guid.NewGuid().ToString();
        await queue.Enqueue(MakeQueueItem(itemId));

        string? processedId = null;
        await queue.Dequeue(async workItem =>
        {
            processedId = workItem.Id;
            return MakeReport(workItem.Id);
        });

        Assert.That(processedId, Is.EqualTo(itemId));

        var (report, status, _) = await queue.Get(itemId);
        Assert.That(status, Is.EqualTo(WorkItemStatus.Completed));
        Assert.That(report, Is.Not.Null);
        Assert.That(report!.FileContent, Is.EqualTo(new byte[] { 1, 2, 3 }));
    }

    [Test]
    public async Task Dequeue_WhenQueueEmpty_CallbackNotInvoked()
    {
        var queue = CreateQueue(Channel);
        bool callbackInvoked = false;

        await queue.Dequeue(async _ =>
        {
            callbackInvoked = true;
            return MakeReport(Guid.NewGuid().ToString());
        });

        Assert.That(callbackInvoked, Is.False);
    }

    [Test]
    public async Task Enqueue_MultipleItems_ProcessedInFifoOrder()
    {
        var queue = CreateQueue(Channel);
        var ids = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };

        // Small delays so timecreatedutc ordering is deterministic.
        foreach (var id in ids)
        {
            await queue.Enqueue(MakeQueueItem(id));
            await Task.Delay(10);
        }

        var processed = new List<string>();
        for (int i = 0; i < ids.Length; i++)
        {
            await queue.Dequeue(async workItem =>
            {
                processed.Add(workItem.Id);
                return MakeReport(workItem.Id);
            });
        }

        Assert.That(processed, Is.EqualTo(ids));
    }

    // -------------------------------------------------------------------------
    // Status transitions (verifies the two-phase transaction fix)
    // -------------------------------------------------------------------------

    [Test]
    public async Task Dequeue_StatusIsProcessing_WhileCallbackIsRunning()
    {
        var queue = CreateQueue(Channel);
        var itemId = Guid.NewGuid().ToString();
        await queue.Enqueue(MakeQueueItem(itemId));

        WorkItemStatus statusDuringCallback = WorkItemStatus.Unknown;

        await queue.Dequeue(async workItem =>
        {
            // The claim transaction has already committed; a fresh connection
            // must see Processing, not Pending and not Completed yet.
            var observer = CreateQueue(workItem.Channel);
            var (_, s, _) = await observer.Get(workItem.Id);
            statusDuringCallback = s;
            return MakeReport(workItem.Id);
        });

        Assert.That(statusDuringCallback, Is.EqualTo(WorkItemStatus.Processing),
            "Status must be Processing while the callback runs (claim transaction committed before callback)");

        var (_, finalStatus, _) = await queue.Get(itemId);
        Assert.That(finalStatus, Is.EqualTo(WorkItemStatus.Completed));
    }

    // The worker saves the report and marks the item Completed in one transaction. A poll
    // that read the report before that commit and the status after it saw Completed with no
    // report, and the server's poll endpoint threw on it. Each item here is polled while the
    // worker commits; the first poll that sees it Completed must carry its report.
    [Test]
    public async Task Get_SeesTheReport_WhenAPollRacesTheWorkersCommit()
    {
        var queue = CreateQueue(Channel);
        for (int i = 0; i < 50; i++)
        {
            var itemId = Guid.NewGuid().ToString();
            await queue.Enqueue(MakeQueueItem(itemId));

            var poller = Task.Run(async () =>
            {
                var observer = CreateQueue(Channel);
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while (DateTime.UtcNow < deadline)
                {
                    var (report, status, _) = await observer.Get(itemId);
                    if (status == WorkItemStatus.Completed)
                        return report;
                }
                throw new TimeoutException($"item {i} never completed");
            });
            await queue.Dequeue(async workItem => MakeReport(workItem.Id));

            Assert.That(await poller, Is.Not.Null, $"item {i}: Completed with no report");
        }
    }

    // -------------------------------------------------------------------------
    // Failure / retry
    // -------------------------------------------------------------------------

    [Test]
    public async Task Dequeue_WhenCallbackThrows_StatusResetsToPending()
    {
        var queue = CreateQueue(Channel);
        var itemId = Guid.NewGuid().ToString();
        await queue.Enqueue(MakeQueueItem(itemId));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await queue.Dequeue(_ => throw new InvalidOperationException("boom"));
        });

        // Status must be back to Pending so the item can be retried.
        var (_, status, _) = await queue.Get(itemId);
        Assert.That(status, Is.EqualTo(WorkItemStatus.Pending));
    }

    [Test]
    public async Task Dequeue_WhenCallbackThrows_IncrementsRetryCount()
    {
        var queue = CreateQueue(Channel);
        var itemId = Guid.NewGuid().ToString();
        await queue.Enqueue(MakeQueueItem(itemId));

        // Swallow the rethrow — we just want the side-effect.
        try { await queue.Dequeue(_ => throw new InvalidOperationException()); } catch { }

        // Attempt a second successful dequeue.
        bool secondAttemptRan = false;
        await queue.Dequeue(async workItem =>
        {
            secondAttemptRan = true;
            return MakeReport(workItem.Id);
        });

        Assert.That(secondAttemptRan, Is.True,
            "Item should be retryable after failure (MaxRetries defaults to 2)");
    }

    [Test]
    public async Task Dequeue_AfterMaxRetries_ItemIsMarkedFailed()
    {
        var queue = CreateQueue(Channel);
        var itemId = Guid.NewGuid().ToString();
        await queue.Enqueue(MakeQueueItem(itemId));

        for (int i = 0; i < 3; i++)
        {
            try { await queue.Dequeue(_ => throw new InvalidOperationException()); } catch { }
        }

        // Parked as Failed rather than left Pending forever: a row that can never be
        // dequeued again must still become eligible for garbage collection.
        var (_, status, _) = await queue.Get(itemId);
        Assert.That(status, Is.EqualTo(WorkItemStatus.Failed));
    }

    [Test]
    public async Task Dequeue_AfterMaxRetries_ItemNotDequeued()
    {
        var queue = CreateQueue(Channel);
        var itemId = Guid.NewGuid().ToString();
        await queue.Enqueue(MakeQueueItem(itemId));

        // Exhaust all retries (MaxRetries = 2, so 3 attempts total).
        for (int i = 0; i < 3; i++)
        {
            try { await queue.Dequeue(_ => throw new InvalidOperationException()); } catch { }
        }

        bool callbackInvoked = false;
        await queue.Dequeue(async _ =>
        {
            callbackInvoked = true;
            return MakeReport(Guid.NewGuid().ToString());
        });

        Assert.That(callbackInvoked, Is.False,
            "Item must not be dequeued after RetryCount exceeds MaxRetries");
    }

    // -------------------------------------------------------------------------
    // Lease expiry — an item stranded by a worker that died must be reclaimable
    // -------------------------------------------------------------------------

    [Test]
    public async Task Dequeue_WhenLeaseHasExpired_ItemIsReclaimed()
    {
        // A negative lease is already expired when it is taken, standing in for a
        // worker that was killed mid-report and left the item sitting in Processing.
        var queue = CreateQueue(Channel, leaseMinutes: -1);
        var itemId = Guid.NewGuid().ToString();
        await queue.Enqueue(MakeQueueItem(itemId));

        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var strandedWorker = queue.Dequeue(async workItem =>
        {
            claimed.SetResult();
            await release.Task;
            return MakeReport(workItem.Id);
        });

        await claimed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        string? reclaimedId = null;
        await CreateQueue(Channel, leaseMinutes: -1).Dequeue(async workItem =>
        {
            reclaimedId = workItem.Id;
            return MakeReport(workItem.Id);
        });

        Assert.That(reclaimedId, Is.EqualTo(itemId),
            "An item whose lease has expired must be reclaimable by another worker");

        release.SetResult();
        // The stranded worker loses the race to save its report; that is expected.
        try { await strandedWorker; } catch { }
    }

    [Test]
    public async Task Dequeue_WhileLeaseIsHeld_ItemIsNotReclaimed()
    {
        var queue = CreateQueue(Channel);
        var itemId = Guid.NewGuid().ToString();
        await queue.Enqueue(MakeQueueItem(itemId));

        var claimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var worker = queue.Dequeue(async workItem =>
        {
            claimed.SetResult();
            await release.Task;
            return MakeReport(workItem.Id);
        });

        await claimed.Task.WaitAsync(TimeSpan.FromSeconds(30));

        bool secondWorkerRan = false;
        await CreateQueue(Channel).Dequeue(async workItem =>
        {
            secondWorkerRan = true;
            return MakeReport(workItem.Id);
        });

        Assert.That(secondWorkerRan, Is.False,
            "An item with a live lease must not be handed to a second worker");

        release.SetResult();
        await worker;
    }

    // -------------------------------------------------------------------------
    // Concurrency — only exercisable against a real DB with proper locking hints
    // -------------------------------------------------------------------------

    [Test]
    public async Task ConcurrentDequeue_EachItemProcessedExactlyOnce()
    {
        var queue = CreateQueue(Channel);
        const int itemCount = 5;
        var ids = Enumerable.Range(0, itemCount).Select(_ => Guid.NewGuid().ToString()).ToArray();
        foreach (var id in ids)
            await queue.Enqueue(MakeQueueItem(id));

        var processedIds = new System.Collections.Concurrent.ConcurrentBag<string>();

        // Eight workers compete for five items.
        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < itemCount; i++)
            {
                await CreateQueue(Channel).Dequeue(async workItem =>
                {
                    processedIds.Add(workItem.Id);
                    await Task.Delay(20); // simulate light work
                    return MakeReport(workItem.Id);
                });
            }
        }));

        await Task.WhenAll(workers);

        Assert.That(processedIds, Has.Count.EqualTo(itemCount),
            "Each item must be processed exactly once regardless of worker count");
        Assert.That(processedIds.Distinct().Count(), Is.EqualTo(itemCount),
            "No item must be processed twice");
    }

    // -------------------------------------------------------------------------
    // Garbage collection
    // -------------------------------------------------------------------------

    [Test]
    public async Task GarbageCollection_DoesNotThrow()
    {
        var queue = CreateQueue(Channel);
        await queue.Enqueue(MakeQueueItem(Guid.NewGuid().ToString()));
        await queue.Dequeue(async workItem => MakeReport(workItem.Id));

        // Nothing is old enough to be deleted here, but the queries must execute cleanly.
        await Assert.DoesNotThrowAsync(async () => await queue.GarbageCollection());
    }

    // -------------------------------------------------------------------------
    // Lease heartbeat
    // -------------------------------------------------------------------------

    [Test]
    public async Task ALongRunningItem_KeepsItsLease_AndIsNotReclaimedByAnotherWorker()
    {
        // A 2 second lease renewed every 300 ms, on an item that takes 5 seconds.
        var holder = CreateQueue(Channel, 0, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(300));
        var other = CreateQueue(Channel, 0, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(300));
        var itemId = Guid.NewGuid().ToString();
        await holder.Enqueue(MakeQueueItem(itemId));

        var started = new TaskCompletionSource();
        var holding = holder.Dequeue(async workItem =>
        {
            started.SetResult();
            await Task.Delay(TimeSpan.FromSeconds(5));
            return MakeReport(workItem.Id);
        });
        await started.Task;

        // Well past the original lease: without renewal this worker would take the item.
        await Task.Delay(TimeSpan.FromSeconds(3.5));
        bool reclaimed = false;
        await other.Dequeue(async workItem =>
        {
            reclaimed = true;
            return MakeReport(workItem.Id);
        });

        await holding;
        Assert.That(reclaimed, Is.False, "the renewed lease kept the item with its holder");
        var (_, status, _) = await holder.Get(itemId);
        Assert.That(status, Is.EqualTo(WorkItemStatus.Completed));
    }

    [Test]
    public async Task AWorkerWhoseLeaseLapsed_CannotOverwriteTheResultOfTheWorkerThatReclaimedIt()
    {
        // No heartbeat and a one second lease: the first worker loses the item while working.
        var stale = CreateQueue(Channel, 0, TimeSpan.FromSeconds(1), TimeSpan.Zero);
        var fresh = CreateQueue(Channel, 0, TimeSpan.FromMinutes(5), TimeSpan.Zero);
        var itemId = Guid.NewGuid().ToString();
        await stale.Enqueue(MakeQueueItem(itemId));

        var reclaimedAndDone = new TaskCompletionSource();
        var staleRun = stale.Dequeue(async workItem =>
        {
            await reclaimedAndDone.Task;
            return MakeReport(workItem.Id, new byte[] { 6, 6, 6 });
        });

        await Task.Delay(TimeSpan.FromSeconds(1.5));
        await fresh.Dequeue(async workItem => MakeReport(workItem.Id, new byte[] { 7 }));
        reclaimedAndDone.SetResult();

        await Assert.ThrowsAsync<LeaseLostException>(async () => await staleRun);
        var (report, status, _) = await fresh.Get(itemId);
        Assert.That(status, Is.EqualTo(WorkItemStatus.Completed));
        Assert.That(report!.FileContent, Is.EqualTo(new byte[] { 7 }), "the reclaiming worker's result stands");
    }

    [Test]
    public async Task RenewLease_IsRefused_ForALockIdThatDoesNotHoldTheItem()
    {
        var queue = CreateQueue(Channel);
        var itemId = Guid.NewGuid().ToString();
        await queue.Enqueue(MakeQueueItem(itemId));
        await queue.Dequeue(async workItem =>
        {
            Assert.That(await queue.RenewLease(workItem.Id, workItem.LockId!), Is.True, "the holder renews");
            Assert.That(await queue.RenewLease(workItem.Id, Guid.NewGuid().ToString()), Is.False, "anyone else does not");
            return MakeReport(workItem.Id);
        });
        Assert.That(await queue.RenewLease(itemId, Guid.NewGuid().ToString()), Is.False, "nor once it is completed");
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    // -------------------------------------------------------------------------
    // Depth (the server's readiness and queue-depth gauge read this)
    // -------------------------------------------------------------------------

    [Test]
    public async Task GetDepth_CountsTheItemsWaitingAndBeingRendered_OnEachChannel()
    {
        var queue = CreateQueue(Channel);
        await queue.Enqueue(MakeQueueItem(Guid.NewGuid().ToString()));
        await queue.Enqueue(MakeQueueItem(Guid.NewGuid().ToString()));

        var before = await queue.GetDepth();
        Assert.That(Depth(before, WorkItemStatus.Pending), Is.EqualTo(2));
        Assert.That(Depth(before, WorkItemStatus.Processing), Is.EqualTo(0));

        long pendingDuring = -1, processingDuring = -1;
        await queue.Dequeue(async workItem =>
        {
            var during = await queue.GetDepth();
            pendingDuring = Depth(during, WorkItemStatus.Pending);
            processingDuring = Depth(during, WorkItemStatus.Processing);
            return MakeReport(workItem.Id);
        });
        Assert.That(pendingDuring, Is.EqualTo(1), "while one renders, one still waits");
        Assert.That(processingDuring, Is.EqualTo(1), "the claimed item counts as being rendered");

        var after = await queue.GetDepth();
        Assert.That(Depth(after, WorkItemStatus.Pending), Is.EqualTo(1));
        Assert.That(Depth(after, WorkItemStatus.Processing), Is.EqualTo(0), "a completed item is counted nowhere");
    }

    private long Depth(IReadOnlyList<QueueDepth> depth, WorkItemStatus status) =>
        depth.Where(d => d.Channel == Channel && d.Status == status).Sum(d => d.Items);

    private static QueueItem MakeQueueItem(string id) => new()
    {
        Id = id,
        ReportTemplate = Array.Empty<byte>(),
        Data = null!
    };

    private static GeneratedReportPoco MakeReport(string id, byte[]? content = null) => new()
    {
        Id = id,
        Format = "pdf",
        GeneratedUtc = DateTime.UtcNow,
        FileContent = content ?? new byte[] { 1, 2, 3 },
        FileName = "test.pdf"
    };
}
