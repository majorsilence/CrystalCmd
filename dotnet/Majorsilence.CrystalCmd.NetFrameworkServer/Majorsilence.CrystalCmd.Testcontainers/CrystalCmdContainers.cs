using System;
using System.Threading;
using System.Threading.Tasks;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using DotNet.Testcontainers.Volumes;
using Majorsilence.CrystalCmd.Client;
using global::Testcontainers.PostgreSql;

namespace Majorsilence.CrystalCmd.Testcontainers
{
    /// <summary>
    /// A CrystalCmd API and its Majorsilence.Crystal worker in containers, with the PostgreSQL
    /// work queue between them. Start one per test run or class, and dispose it at the end.
    /// </summary>
    /// <remarks>
    /// Every request goes to the Majorsilence.Crystal worker, so a report it cannot render (one
    /// with a chart or a cross-tab, say) is refused with HTTP 400.
    /// </remarks>
    public sealed class CrystalCmdContainers : IAsyncDisposable
    {
        private const ushort ApiPort = 5000;
        private const ushort WorkerHealthPort = 8080;
        // The home of the user both images run as, which owns it. A volume that is mounted over a
        // folder of the image takes its owner, so both containers can write to this one.
        private const string SharedFolder = "/home/app";
        private const string DatabaseHost = "postgres";
        private const string Database = "crystalcmd";

        private readonly INetwork _network;
        private readonly IVolume _reports;
        private readonly PostgreSqlContainer _postgres;
        private readonly IContainer _api;
        private readonly IContainer _worker;

        /// <summary>Describes the containers. Nothing runs until <see cref="StartAsync"/>.</summary>
        public CrystalCmdContainers(CrystalCmdOptions? options = null)
        {
            options ??= new CrystalCmdOptions();

            // Letters and digits only, so it needs no quoting in the connection string.
            var databasePassword = Guid.NewGuid().ToString("N");
            var queue = $"Server={DatabaseHost};Port=5432;Database={Database};Userid={Database};Password={databasePassword};";

            _network = new NetworkBuilder().Build();
            // The file store v2 reports are kept in, which the API and the worker share.
            _reports = new VolumeBuilder().Build();

            _postgres = new PostgreSqlBuilder(options.PostgreSqlImage)
                .WithNetwork(_network)
                .WithNetworkAliases(DatabaseHost)
                .WithDatabase(Database)
                .WithUsername(Database)
                .WithPassword(databasePassword)
                .Build();

            _api = new ContainerBuilder(options.ApiImage)
                .WithNetwork(_network)
                .WithEnvironment("ASPNETCORE_URLS", $"http://+:{ApiPort}")
                .WithEnvironment("WorkQueue__SqlType", "psql")
                .WithEnvironment("WorkQueue__SqlConnection", queue)
                .WithEnvironment("Storage__ConnectionString", $"root={SharedFolder}/reports")
                .WithVolumeMount(_reports, SharedFolder)
                .WithEnvironment("Credentials__Username", Username)
                .WithEnvironment("Credentials__Password", Password)
                .WithEnvironment("Routing__DefaultBackend", "RptEngine")
                .WithPortBinding(ApiPort, true)
                .WithWaitStrategy(Ready(ApiPort, options.StartupTimeout))
                .Build();

            var worker = new ContainerBuilder(options.WorkerImage)
                .WithNetwork(_network)
                .WithEnvironment("WorkQueue__SqlType", "psql")
                .WithEnvironment("WorkQueue__SqlConnection", queue)
                .WithEnvironment("Storage__ConnectionString", $"root={SharedFolder}/reports")
                .WithVolumeMount(_reports, SharedFolder)
                .WithEnvironment("Health__Port", WorkerHealthPort.ToString())
                .WithPortBinding(WorkerHealthPort, true)
                .WithWaitStrategy(Ready(WorkerHealthPort, options.StartupTimeout));
            if (!string.IsNullOrWhiteSpace(options.Culture))
                worker = worker.WithEnvironment("LANG", options.Culture);
            _worker = worker.Build();
        }

        /// <summary>The user name the API accepts.</summary>
        public string Username { get; } = "crystalcmd";

        /// <summary>The password the API accepts, different for every instance.</summary>
        public string Password { get; } = Guid.NewGuid().ToString("N");

        /// <summary>The API's address on this machine. Available once started.</summary>
        public Uri BaseAddress =>
            new UriBuilder(Uri.UriSchemeHttp, _api.Hostname, _api.GetMappedPublicPort(ApiPort)).Uri;

        /// <summary>
        /// Starts the containers and returns once the worker has rendered its sample report, so
        /// the first request does not wait for it.
        /// </summary>
        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            await _postgres.StartAsync(cancellationToken).ConfigureAwait(false);
            // The API creates the queue's tables, which the worker polls.
            await _api.StartAsync(cancellationToken).ConfigureAwait(false);
            await _worker.StartAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// A client for the API, signed in. Available once started. It asks for the result more
        /// often than the client does by default, since a test's reports are small.
        /// </summary>
        public ReportV2Client CreateClient() =>
            ReportV2Client.WithBasicAuth(BaseAddress.ToString(), Username, Password,
                new ReportV2ClientOptions
                {
                    PollInterval = TimeSpan.FromMilliseconds(200),
                    MaxWait = TimeSpan.FromMinutes(5),
                });

        /// <summary>The API's and the worker's output, for a test that failed.</summary>
        public async Task<string> GetLogsAsync(CancellationToken cancellationToken = default)
        {
            var api = await _api.GetLogsAsync(ct: cancellationToken).ConfigureAwait(false);
            var worker = await _worker.GetLogsAsync(ct: cancellationToken).ConfigureAwait(false);
            return string.Join(Environment.NewLine,
                "--- api", api.Stdout, api.Stderr, "--- worker", worker.Stdout, worker.Stderr);
        }

        /// <summary>Stops and removes the containers and their network and volume.</summary>
        public async ValueTask DisposeAsync()
        {
            await _worker.DisposeAsync().ConfigureAwait(false);
            await _api.DisposeAsync().ConfigureAwait(false);
            await _postgres.DisposeAsync().ConfigureAwait(false);
            await _reports.DisposeAsync().ConfigureAwait(false);
            await _network.DisposeAsync().ConfigureAwait(false);
        }

        // Asked from outside: the images have no shell or curl to run a check in the container.
        private static IWaitForContainerOS Ready(ushort port, TimeSpan timeout) =>
            Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(
                request => request.ForPort(port).ForPath("/healthz/ready"),
                wait => wait.WithTimeout(timeout));
    }
}
