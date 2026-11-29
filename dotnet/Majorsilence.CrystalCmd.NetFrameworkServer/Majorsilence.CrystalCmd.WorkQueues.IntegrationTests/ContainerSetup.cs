using Testcontainers.MsSql;
using Testcontainers.PostgreSql;

namespace Majorsilence.CrystalCmd.WorkQueues.IntegrationTests;

/// <summary>
/// Starts SQL Server and PostgreSQL containers once for the entire test assembly run.
/// A container that cannot start skips its database's fixture (e.g. on Windows CI runners, which
/// cannot run Linux containers), except where CRYSTALCMD_REQUIRE_CONTAINERS says it must start
/// (the Linux build pipeline), where the fixture fails. Either way the SQLite tests still run.
/// </summary>
[SetUpFixture]
public class ContainerSetup
{
#pragma warning disable NUnit1032
    public static MsSqlContainer? SqlServer { get; private set; }
    public static PostgreSqlContainer? PostgreSql { get; private set; }
#pragma warning restore NUnit1032

    public static string? SqlServerUnavailableReason { get; private set; }
    public static string? PostgreSqlUnavailableReason { get; private set; }

    /// <summary>Fails where the containers are required, and skips elsewhere.</summary>
    public static void Unavailable(string message)
    {
        if (Environment.GetEnvironmentVariable("CRYSTALCMD_REQUIRE_CONTAINERS") == "true")
        {
            Assert.Fail(message);
        }

        Assert.Ignore(message);
    }

    [OneTimeSetUp]
    public async Task StartContainers()
    {
        var sqlServerStart = TryStart(() => new MsSqlBuilder().Build());
        var postgreSqlStart = TryStart(() => new PostgreSqlBuilder().Build());

        (SqlServer, SqlServerUnavailableReason) = await sqlServerStart;
        (PostgreSql, PostgreSqlUnavailableReason) = await postgreSqlStart;
    }

    [OneTimeTearDown]
    public async Task StopContainers()
    {
        var pending = new List<Task>();
        if (SqlServer is not null)
        {
            pending.Add(SqlServer.DisposeAsync().AsTask());
        }

        if (PostgreSql is not null)
        {
            pending.Add(PostgreSql.DisposeAsync().AsTask());
        }

        await Task.WhenAll(pending);
    }

    private static async Task<(TContainer? Container, string? UnavailableReason)> TryStart<TContainer>(
        Func<TContainer> build)
        where TContainer : DotNet.Testcontainers.Containers.IContainer
    {
        TContainer container;
        try
        {
            // Build() already throws when no Docker endpoint is reachable at all.
            container = build();
        }
        catch (Exception ex)
        {
            return (default, ex.Message);
        }

        try
        {
            await container.StartAsync();
            return (container, null);
        }
        catch (Exception ex)
        {
            await container.DisposeAsync();
            return (default, ex.Message);
        }
    }
}
