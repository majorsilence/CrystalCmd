using System.Security.Cryptography;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Majorsilence.CrystalCmd.Storage;

namespace Majorsilence.CrystalCmd.V2.Tests.Storage;

/// <summary>
/// What every file store must do, run against each provider: a folder, RustFS (S3) and an
/// OpenSSH SFTP server. A container that cannot start skips its fixture,
/// except where CRYSTALCMD_REQUIRE_CONTAINERS says it must start (the Linux build pipeline).
/// </summary>
public abstract class FileStoreContractTests
{
    protected IFileStore Store { get; set; } = null!;

    /// <summary>Each test works under its own prefix, so tests never see each other's files.</summary>
    protected string Prefix { get; private set; } = "";

    [SetUp]
    public void NewPrefix() => Prefix = "t" + Guid.NewGuid().ToString("N");

    private string Key(string name) => Prefix + "/" + name;

    protected static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        new Random(count).NextBytes(bytes);
        return bytes;
    }

    private async Task<byte[]> Download(string key, long offset = 0, long? length = null)
    {
        using var ms = new MemoryStream();
        await Store.DownloadAsync(key, ms, offset, length);
        return ms.ToArray();
    }

    [Test]
    public async Task Upload_ThenDownload_RoundTrips()
    {
        var data = RandomBytes(1000);
        await Store.UploadAsync(Key("a/b/file.bin"), new MemoryStream(data));
        Assert.That(await Download(Key("a/b/file.bin")), Is.EqualTo(data));
    }

    [Test]
    public async Task Upload_LargerThanOnePart_FromANonSeekableStream_RoundTrips()
    {
        // 12 MB over 5 MB S3 parts is three parts, the last one short. The source cannot
        // seek or report its length, as an HTTP request body cannot.
        var data = RandomBytes(12 * 1024 * 1024 + 123);
        await Store.UploadAsync(Key("big.bin"), new ForwardOnlyStream(new MemoryStream(data)));

        var info = await Store.GetInfoAsync(Key("big.bin"));
        Assert.That(info!.Size, Is.EqualTo(data.Length));
        Assert.That(SHA256.HashData(await Download(Key("big.bin"))), Is.EqualTo(SHA256.HashData(data)));
    }

    [Test]
    public async Task Upload_EmptyStream_IsAnEmptyFile()
    {
        await Store.UploadAsync(Key("empty"), new MemoryStream());
        Assert.That((await Store.GetInfoAsync(Key("empty")))!.Size, Is.EqualTo(0));
        Assert.That(await Download(Key("empty")), Is.Empty);
    }

    [Test]
    public async Task Upload_ExistingKey_IsReplaced()
    {
        await Store.UploadAsync(Key("f"), new MemoryStream(new byte[] { 1, 2, 3 }));
        await Store.UploadAsync(Key("f"), new MemoryStream(new byte[] { 9 }));
        Assert.That(await Download(Key("f")), Is.EqualTo(new byte[] { 9 }));
    }

    [Test]
    public async Task Download_Range_ReturnsJustThoseBytes()
    {
        var data = RandomBytes(10_000);
        await Store.UploadAsync(Key("r"), new MemoryStream(data));

        Assert.That(await Download(Key("r"), 100, 50), Is.EqualTo(data.Skip(100).Take(50).ToArray()));
        Assert.That(await Download(Key("r"), 9_990), Is.EqualTo(data.Skip(9_990).ToArray()));
        Assert.That(await Download(Key("r"), 9_990, 1_000), Is.EqualTo(data.Skip(9_990).ToArray()), "a length past the end stops at the end");
    }

    [Test]
    public async Task Download_MissingKey_IsFileNotFound()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => Download(Key("nope")));
    }

    [Test]
    public async Task GetInfo_MissingKey_IsNull()
    {
        Assert.That(await Store.GetInfoAsync(Key("nope")), Is.Null);
    }

    [Test]
    public async Task List_ReturnsEveryFileUnderThePrefix_AtAnyDepth_AndNothingElse()
    {
        await Store.UploadAsync(Key("x/1"), new MemoryStream(new byte[] { 1 }));
        await Store.UploadAsync(Key("x/y/2"), new MemoryStream(new byte[] { 1, 2 }));
        await Store.UploadAsync(Key("xz/3"), new MemoryStream(new byte[] { 1 }));

        var listed = await Store.ListAsync(Key("x"));
        Assert.That(listed.Select(i => i.Key), Is.EquivalentTo(new[] { Key("x/1"), Key("x/y/2") }));
        Assert.That(listed.Single(i => i.Key == Key("x/y/2")).Size, Is.EqualTo(2));
        Assert.That(await Store.ListAsync(Key("missing")), Is.Empty);
    }

    [Test]
    public async Task Delete_RemovesTheFile_AndAMissingKeyIsNotAnError()
    {
        await Store.UploadAsync(Key("d"), new MemoryStream(new byte[] { 1 }));
        await Store.DeleteAsync(Key("d"));
        await Store.DeleteAsync(Key("d"));
        Assert.That(await Store.GetInfoAsync(Key("d")), Is.Null);
    }

    [Test]
    public async Task DeletePrefix_RemovesEverythingUnderIt_AndNothingBeside()
    {
        await Store.UploadAsync(Key("p/1"), new MemoryStream(new byte[] { 1 }));
        await Store.UploadAsync(Key("p/q/2"), new MemoryStream(new byte[] { 1 }));
        await Store.UploadAsync(Key("keep/3"), new MemoryStream(new byte[] { 1 }));

        await Store.DeletePrefixAsync(Key("p"));

        Assert.That(await Store.ListAsync(Key("p")), Is.Empty);
        Assert.That(await Store.ListAsync(Key("keep")), Has.Count.EqualTo(1));
    }

    [TestCase("../escape")]
    [TestCase("/rooted")]
    [TestCase("a//b")]
    [TestCase("a/./b")]
    [TestCase("a\\b")]
    [TestCase("c:/x")]
    [TestCase("trailing/")]
    public async Task InvalidKeys_AreRefused(string key)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store.UploadAsync(key, new MemoryStream(new byte[] { 1 })));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.GetInfoAsync(key));
    }

    /// <summary>A stream that reads forward only and does not know its length.</summary>
    protected sealed class ForwardOnlyStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, 7919));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, Math.Min(count, 7919), cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer[..Math.Min(buffer.Length, 7919)], cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

[TestFixture]
public class FileSystemFileStoreTests : FileStoreContractTests
{
    private string _root = "";

    [OneTimeSetUp]
    public void Create()
    {
        _root = Path.Combine(Path.GetTempPath(), "crystalcmd-store-tests-" + Guid.NewGuid().ToString("N"));
        Store = new FileSystemFileStore(_root);
    }

    [OneTimeTearDown]
    public void Remove()
    {
        Store.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Test]
    public async Task AnInterruptedUpload_LeavesNoFileUnderTheKey()
    {
        var failing = new FailAfterStream(new MemoryStream(RandomBytes(5_000_000)), 1_000_000);
        await Assert.ThrowsAsync<IOException>(() => Store.UploadAsync(Prefix + "/half", failing));
        Assert.That(await Store.GetInfoAsync(Prefix + "/half"), Is.Null);
        Assert.That(Directory.GetFiles(Path.Combine(_root, Prefix)), Is.Empty, "the partial file is removed");
    }

    private sealed class FailAfterStream(Stream inner, long failAt) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_read >= failAt) throw new IOException("connection reset");
            int n = inner.Read(buffer, offset, (int)Math.Min(count, failAt - _read));
            _read += n;
            return n;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var tmp = new byte[buffer.Length];
            int n = Read(tmp, 0, tmp.Length);
            tmp.AsSpan(0, n).CopyTo(buffer.Span);
            return ValueTask.FromResult(n);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

[TestFixture]
public class S3FileStoreTests : FileStoreContractTests
{
    private IContainer? _s3; // the S3-compatible container (RustFS)

    [OneTimeSetUp]
    public async Task StartS3()
    {
        try
        {
            // RustFS: an S3-compatible store with a public image (MinIO no longer publishes one).
            _s3 = new ContainerBuilder("rustfs/rustfs:latest")
                .WithEnvironment("RUSTFS_ACCESS_KEY", "crystalcmd")
                .WithEnvironment("RUSTFS_SECRET_KEY", "crystalcmd-secret")
                .WithPortBinding(9000, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPath("/health").ForPort(9000)))
                .Build();
            await _s3.StartAsync();
        }
        catch (Exception ex) when (Environment.GetEnvironmentVariable("CRYSTALCMD_REQUIRE_CONTAINERS") != "true")
        {
            Assert.Ignore($"RustFS container unavailable: {ex.Message}");
        }

        Store = FileStoreFactory.Create("s3",
            $"endpoint={_s3.Hostname}:{_s3.GetMappedPublicPort(9000)};bucket=crystalcmd-tests;accesskey=crystalcmd;secretkey=crystalcmd-secret;secure=false;createbucket=true;partsizemb=5;downloadchunkmb=1");
    }

    [OneTimeTearDown]
    public async Task StopS3()
    {
        Store?.Dispose();
        if (_s3 is not null) await _s3.DisposeAsync();
    }

    [Test]
    public async Task WrongCredentials_AreReported()
    {
        using var bad = FileStoreFactory.Create("s3",
            $"endpoint={_s3!.Hostname}:{_s3.GetMappedPublicPort(9000)};bucket=crystalcmd-tests;accesskey=crystalcmd;secretkey=wrong;secure=false");
        var ex = await Assert.ThrowsAsync<IOException>(() => bad.UploadAsync("x", new MemoryStream(new byte[] { 1 })));
        Assert.That(ex!.Message, Does.Contain("403"));
    }
}

[TestFixture]
public class SftpFileStoreTests : FileStoreContractTests
{
    private IContainer? _sftp;
    private string _connection = "";

    [OneTimeSetUp]
    public async Task StartSftp()
    {
        try
        {
            _sftp = new ContainerBuilder("atmoz/sftp:alpine")
                .WithCommand("crystalcmd:crystalcmd-secret:::upload")
                .WithPortBinding(22, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server listening on"))
                .Build();
            await _sftp.StartAsync();
        }
        catch (Exception ex) when (Environment.GetEnvironmentVariable("CRYSTALCMD_REQUIRE_CONTAINERS") != "true")
        {
            Assert.Ignore($"SFTP container unavailable: {ex.Message}");
        }

        _connection = $"host={_sftp.Hostname};port={_sftp.GetMappedPublicPort(22)};username=crystalcmd;password=crystalcmd-secret;root=upload/store";
        Store = FileStoreFactory.Create("sftp", _connection + ";allowanyhostkey=true");
    }

    [OneTimeTearDown]
    public async Task StopSftp()
    {
        Store?.Dispose();
        if (_sftp is not null) await _sftp.DisposeAsync();
    }

    [Test]
    public void AnUnpinnedHostKey_IsRefusedAtConfiguration()
    {
        Assert.Throws<ArgumentException>(() => FileStoreFactory.Create("sftp", _connection));
    }

    [Test]
    public async Task AHostKeyThatDoesNotMatchThePin_IsRefused()
    {
        using var pinned = FileStoreFactory.Create("sftp", _connection + ";hostkeysha256=SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        await Assert.CatchAsync<Exception>(() => pinned.GetInfoAsync("x"));
    }

    [Test]
    public async Task ConcurrentTransfers_AllComplete()
    {
        var files = Enumerable.Range(0, 12).Select(i => (Key: $"{Prefix}/c/{i}", Data: RandomBytes(200_000 + i))).ToList();
        await Task.WhenAll(files.Select(f => Store.UploadAsync(f.Key, new MemoryStream(f.Data))));
        foreach (var f in files)
        {
            using var ms = new MemoryStream();
            await Store.DownloadAsync(f.Key, ms);
            Assert.That(ms.ToArray(), Is.EqualTo(f.Data));
        }
    }
}
