using System.Net.Http.Headers;
using System.Text;
using Majorsilence.CrystalCmd.Client;
using Majorsilence.CrystalCmd.Common;
using Majorsilence.CrystalCmd.RptEngine;
using Majorsilence.CrystalCmd.Storage;
using Majorsilence.CrystalCmd.WorkQueues;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Majorsilence.CrystalCmd.V2.Tests.EndToEnd;

/// <summary>
/// The real API in process, a real RptEngine queue worker beside it, and the SQLite queue and
/// folder store they share: the deployment shape, on one machine. Configured the way an
/// operator would, through environment variables.
/// </summary>
public sealed class V2Server : IAsyncDisposable
{
    public const string User = "v2-tests";
    public const string Password = "v2-tests-secret";

    private readonly string _root;
    private readonly WebApplicationFactory<Majorsilence.CrystalCmd.Server.Program> _factory;
    private readonly QueueProcessor _worker;
    private readonly Dictionary<string, string?> _previous = new();

    public FileSystemFileStore Store { get; }
    public string QueueConnection { get; }

    /// <param name="settings">Further settings, as environment variables, for this server.</param>
    public V2Server(params (string Name, string Value)[] settings)
    {
        _root = Path.Combine(Path.GetTempPath(), "crystalcmd-v2-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        QueueConnection = $"Data Source={Path.Combine(_root, "queue.db")};";
        string storeRoot = Path.Combine(_root, "store");

        Set("WorkQueue__SqlType", "sqlite");
        Set("WorkQueue__SqlConnection", QueueConnection);
        Set("Storage__Provider", "filesystem");
        Set("Storage__ConnectionString", "root=" + storeRoot);
        Set("Credentials__Username", User);
        Set("Credentials__Password", Password);
        Set("Routing__DefaultBackend", "RptEngine");
        foreach (var (name, value) in settings) Set(name, value);

        _factory = new WebApplicationFactory<Majorsilence.CrystalCmd.Server.Program>();
        Store = new FileSystemFileStore(storeRoot);

        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddEnvironmentVariables().Build();
        _worker = new QueueProcessor(NullLogger.Instance, QueueChannels.RptEngineReports,
            new RptEngineExporter(NullLogger.Instance), new RptEngineAnalyzer(),
            () => WorkQueue.CreateDefault(QueueChannels.RptEngineReports, config),
            Path.Combine(_root, "worker"), Store);
        _worker.Start();
    }

    private void Set(string name, string value)
    {
        _previous[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    /// <summary>An HTTP client into the in-process server, signed in.</summary>
    public HttpClient Http(string? user = null, string? password = null)
    {
        var client = _factory.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes((user ?? User) + ":" + (password ?? Password))));
        return client;
    }

    public ReportV2Client Client(ReportV2ClientOptions? options = null) =>
        new ReportV2Client(Http(), options ?? new ReportV2ClientOptions { PollInterval = TimeSpan.FromMilliseconds(200), MaxWait = TimeSpan.FromMinutes(2) });

    public async ValueTask DisposeAsync()
    {
        _worker.Stop();
        await _factory.DisposeAsync();
        Store.Dispose();
        foreach (var (name, value) in _previous) Environment.SetEnvironmentVariable(name, value);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }
}
