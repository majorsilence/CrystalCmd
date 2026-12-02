namespace Majorsilence.CrystalCmd.WorkQueues
{
    /// <summary>How many items on one channel are in one state, from <see cref="WorkQueue.GetDepth"/>.</summary>
    public sealed class QueueDepth
    {
        public QueueDepth(string channel, WorkItemStatus status, long items)
        {
            Channel = channel;
            Status = status;
            Items = items;
        }

        public string Channel { get; }

        /// <summary><see cref="WorkItemStatus.Pending"/> or <see cref="WorkItemStatus.Processing"/>.</summary>
        public WorkItemStatus Status { get; }

        public long Items { get; }
    }
}
