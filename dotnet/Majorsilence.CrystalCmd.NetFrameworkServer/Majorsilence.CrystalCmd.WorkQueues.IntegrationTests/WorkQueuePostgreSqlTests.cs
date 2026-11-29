namespace Majorsilence.CrystalCmd.WorkQueues.IntegrationTests;

[TestFixture]
[Category("Integration")]
[Category("PostgreSql")]
public class WorkQueuePostgreSqlTests : WorkQueueTestBase
{
    [OneTimeSetUp]
    public void RequireContainer()
    {
        if (ContainerSetup.PostgreSql is null)
        {
            ContainerSetup.Unavailable($"PostgreSQL container is not available on this host: {ContainerSetup.PostgreSqlUnavailableReason}");
        }
    }

    protected override WorkQueue CreateQueue(string channel, int leaseMinutes, TimeSpan? leaseDuration = null, TimeSpan? heartbeat = null)
    {
        var sqlDefs = new WorkQueueSqlDefs(SqlType.PostgreSQL);
        return new WorkQueue(sqlDefs, SqlType.PostgreSQL,
            ContainerSetup.PostgreSql!.GetConnectionString(), channel, leaseMinutes, leaseDuration, heartbeat);
    }
}
