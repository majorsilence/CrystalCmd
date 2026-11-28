using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace Majorsilence.CrystalCmd.Storage
{
    public sealed class SftpFileStoreOptions
    {
        public string Host { get; set; } = "";
        public int Port { get; set; } = 22;
        public string Username { get; set; } = "";
        public string? Password { get; set; }
        public string? PrivateKeyPath { get; set; }
        public string? PrivateKeyPassphrase { get; set; }

        /// <summary>The folder on the server every key is under, e.g. <c>/upload/crystalcmd</c>.</summary>
        public string Root { get; set; } = ".";

        /// <summary>
        /// The server's host key fingerprint, SHA-256 in base64 as <c>ssh-keygen -lf</c> prints
        /// it (with or without the <c>SHA256:</c> prefix). A server presenting another key is
        /// refused.
        /// </summary>
        public string? HostKeySha256 { get; set; }

        /// <summary>Accept any host key. For testing only: it allows a man in the middle.</summary>
        public bool AllowAnyHostKey { get; set; }

        /// <summary>How many SFTP sessions to keep open, and so how many transfers run at once.</summary>
        public int MaxConnections { get; set; } = 4;

        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

        public int MaxAttempts { get; set; } = 3;

        /// <summary>
        /// Write each file under a temporary name and rename it into place, so no reader sees
        /// half of one (the default). Off, a file is written straight to its name: for drop
        /// boxes that refuse renames.
        /// </summary>
        public bool AtomicUpload { get; set; } = true;

        public static SftpFileStoreOptions FromSettings(Dictionary<string, string> settings)
        {
            const string p = FileStoreFactory.Sftp;
            return new SftpFileStoreOptions
            {
                Host = FileStoreFactory.Require(settings, "host", p),
                Port = FileStoreFactory.GetInt(settings, "port", 22),
                Username = FileStoreFactory.Require(settings, "username", p),
                Password = FileStoreFactory.Get(settings, "password"),
                PrivateKeyPath = FileStoreFactory.Get(settings, "privatekeypath"),
                PrivateKeyPassphrase = FileStoreFactory.Get(settings, "privatekeypassphrase"),
                Root = FileStoreFactory.Get(settings, "root") ?? ".",
                HostKeySha256 = FileStoreFactory.Get(settings, "hostkeysha256"),
                AllowAnyHostKey = FileStoreFactory.GetBool(settings, "allowanyhostkey", false),
                MaxConnections = Math.Max(1, FileStoreFactory.GetInt(settings, "maxconnections", 4)),
                AtomicUpload = FileStoreFactory.GetBool(settings, "atomicupload", true),
            };
        }
    }

    /// <summary>
    /// Files on an SFTP server. A file is written under a temporary name and renamed into
    /// place when complete. Sessions are pooled, so concurrent transfers do not queue behind
    /// one another on a single channel.
    /// </summary>
    public sealed class SftpFileStore : IFileStore
    {
        private const int BufferSize = 256 * 1024;
        private const string PartialSuffix = ".partial";

        private readonly SftpFileStoreOptions _options;
        private readonly string _root;
        private readonly ConcurrentBag<SftpClient> _idle = new ConcurrentBag<SftpClient>();
        private readonly SemaphoreSlim _slots;
        private bool _disposed;

        public SftpFileStore(SftpFileStoreOptions options)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.Host)) throw new ArgumentException("Host is required.", nameof(options));
            if (string.IsNullOrWhiteSpace(options.Username)) throw new ArgumentException("Username is required.", nameof(options));
            if (string.IsNullOrEmpty(options.Password) && string.IsNullOrEmpty(options.PrivateKeyPath))
                throw new ArgumentException("A password or a private key path is required.", nameof(options));
            if (string.IsNullOrWhiteSpace(options.HostKeySha256) && !options.AllowAnyHostKey)
                throw new ArgumentException(
                    "Pin the SFTP server's host key with hostkeysha256 (from ssh-keygen -lf), or set allowanyhostkey=true for testing.",
                    nameof(options));

            _root = string.IsNullOrWhiteSpace(options.Root) ? "." : options.Root.TrimEnd('/');
            if (_root.Length == 0) _root = "/";
            _slots = new SemaphoreSlim(Math.Max(1, options.MaxConnections));
        }

        private string RemotePath(string key) => (_root == "/" ? "" : _root) + "/" + FileStoreKey.Validate(key);

        private string RemoteFolder(string prefix)
        {
            prefix = FileStoreKey.ValidatePrefix(prefix);
            return prefix.Length == 0 ? _root : (_root == "/" ? "" : _root) + "/" + prefix;
        }

        // ---------------------------------------------------------------- operations

        public Task UploadAsync(string key, Stream content, CancellationToken cancellationToken = default)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            var path = RemotePath(key);
            // Not retried: the source stream cannot be rewound in general.
            return WithClientAsync(async client =>
            {
                EnsureDirectory(client, ParentOf(path));
                if (!_options.AtomicUpload)
                {
                    using (var direct = client.Open(path, FileMode.Create, FileAccess.Write))
                    {
                        await content.CopyToAsync(direct, BufferSize, cancellationToken).ConfigureAwait(false);
                        await direct.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                    return true;
                }
                var partial = path + "." + Guid.NewGuid().ToString("N") + PartialSuffix;
                try
                {
                    using (var remote = client.Open(partial, FileMode.CreateNew, FileAccess.Write))
                    {
                        await content.CopyToAsync(remote, BufferSize, cancellationToken).ConfigureAwait(false);
                        await remote.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                    Replace(client, partial, path);
                }
                catch
                {
                    TryDeleteFile(client, partial);
                    throw;
                }
                return true;
            }, retry: false, cancellationToken);
        }

        public async Task DownloadAsync(string key, Stream destination, long offset = 0, long? length = null,
            CancellationToken cancellationToken = default)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            var path = RemotePath(key);
            long position = offset;
            long? end = length.HasValue ? offset + length.Value : (long?)null;

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await WithClientAsync(async client =>
                    {
                        if (!client.Exists(path))
                            throw new FileNotFoundException($"No file in the store has key '{key}'.", key);
                        using var remote = client.Open(path, FileMode.Open, FileAccess.Read);
                        if (position > 0) remote.Seek(position, SeekOrigin.Begin);
                        var buffer = new byte[BufferSize];
                        while (!end.HasValue || position < end.Value)
                        {
                            int toRead = end.HasValue ? (int)Math.Min(buffer.Length, end.Value - position) : buffer.Length;
                            int read = await remote.ReadAsync(buffer, 0, toRead, cancellationToken).ConfigureAwait(false);
                            if (read == 0) break;
                            await destination.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                            position += read;
                        }
                        return true;
                    }, retry: false, cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (attempt < _options.MaxAttempts && IsTransient(ex, cancellationToken))
                {
                    // Resume from the byte the failed attempt reached.
                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        public Task<FileStoreItem?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
        {
            var path = RemotePath(key);
            return WithClientAsync(client =>
            {
                if (!client.Exists(path)) return Task.FromResult<FileStoreItem?>(null);
                var attributes = client.GetAttributes(path);
                if (attributes.IsDirectory) return Task.FromResult<FileStoreItem?>(null);
                return Task.FromResult<FileStoreItem?>(new FileStoreItem(key, attributes.Size, attributes.LastWriteTimeUtc));
            }, retry: true, cancellationToken);
        }

        public Task<IReadOnlyList<FileStoreItem>> ListAsync(string prefix, CancellationToken cancellationToken = default)
        {
            var folder = RemoteFolder(prefix);
            var keyPrefix = FileStoreKey.ValidatePrefix(prefix);
            return WithClientAsync(client =>
            {
                var items = new List<FileStoreItem>();
                if (client.Exists(folder))
                    Walk(client, folder, keyPrefix, items, cancellationToken);
                return Task.FromResult<IReadOnlyList<FileStoreItem>>(items.OrderBy(i => i.Key, StringComparer.Ordinal).ToList());
            }, retry: true, cancellationToken);
        }

        private static void Walk(SftpClient client, string folder, string keyPrefix, List<FileStoreItem> items, CancellationToken ct)
        {
            foreach (var entry in client.ListDirectory(folder))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Name == "." || entry.Name == "..") continue;
                var key = keyPrefix.Length == 0 ? entry.Name : keyPrefix + "/" + entry.Name;
                if (entry.IsDirectory)
                    Walk(client, entry.FullName, key, items, ct);
                else if (entry.IsRegularFile && !entry.Name.EndsWith(PartialSuffix, StringComparison.Ordinal))
                    items.Add(new FileStoreItem(key, entry.Length, entry.LastWriteTimeUtc));
            }
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            var path = RemotePath(key);
            return WithClientAsync(client =>
            {
                TryDeleteFile(client, path);
                return Task.FromResult(true);
            }, retry: true, cancellationToken);
        }

        public Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken = default)
        {
            var folder = RemoteFolder(prefix);
            bool isRoot = FileStoreKey.ValidatePrefix(prefix).Length == 0;
            return WithClientAsync(client =>
            {
                if (client.Exists(folder))
                    DeleteTree(client, folder, deleteSelf: !isRoot, cancellationToken);
                return Task.FromResult(true);
            }, retry: true, cancellationToken);
        }

        private static void DeleteTree(SftpClient client, string folder, bool deleteSelf, CancellationToken ct)
        {
            foreach (var entry in client.ListDirectory(folder).ToList())
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Name == "." || entry.Name == "..") continue;
                if (entry.IsDirectory) DeleteTree(client, entry.FullName, deleteSelf: true, ct);
                else TryDeleteFile(client, entry.FullName);
            }
            if (deleteSelf)
            {
                try { client.DeleteDirectory(folder); }
                catch (SftpPathNotFoundException) { }
            }
        }

        // ---------------------------------------------------------------- helpers

        private static string ParentOf(string path)
        {
            int idx = path.LastIndexOf('/');
            return idx <= 0 ? (idx == 0 ? "/" : ".") : path.Substring(0, idx);
        }

        private static void EnsureDirectory(SftpClient client, string folder)
        {
            if (folder == "." || folder == "/" || client.Exists(folder)) return;
            EnsureDirectory(client, ParentOf(folder));
            try { client.CreateDirectory(folder); }
            catch (SshException) when (client.Exists(folder)) { /* created concurrently */ }
        }

        private static void Replace(SftpClient client, string source, string destination)
        {
            try
            {
                // posix-rename@openssh.com replaces the destination atomically.
                client.RenameFile(source, destination, isPosix: true);
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is SshException)
            {
                // A server without the extension: plain rename refuses an existing target.
                TryDeleteFile(client, destination);
                client.RenameFile(source, destination);
            }
        }

        private static void TryDeleteFile(SftpClient client, string path)
        {
            try { client.DeleteFile(path); }
            catch (SftpPathNotFoundException) { }
        }

        private static bool IsTransient(Exception ex, CancellationToken ct) =>
            !ct.IsCancellationRequested
            && ex is not FileNotFoundException
            && (ex is SshConnectionException || ex is SshOperationTimeoutException || ex is IOException
                || ex is System.Net.Sockets.SocketException || ex is ObjectDisposedException);

        private async Task<T> WithClientAsync<T>(Func<SftpClient, Task<T>> operation, bool retry, CancellationToken ct)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SftpFileStore));
            for (int attempt = 1; ; attempt++)
            {
                await _slots.WaitAsync(ct).ConfigureAwait(false);
                SftpClient? client = null;
                bool healthy = true;
                try
                {
                    client = Rent();
                    if (!client.IsConnected)
                        await Task.Run(() => client.Connect(), ct).ConfigureAwait(false);
                    return await operation(client).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsTransient(ex, ct))
                {
                    healthy = false;
                    if (!retry || attempt >= _options.MaxAttempts) throw;
                }
                finally
                {
                    if (client != null)
                    {
                        if (healthy && client.IsConnected) _idle.Add(client);
                        else DisposeQuietly(client);
                    }
                    _slots.Release();
                }
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            }
        }

        private SftpClient Rent() => _idle.TryTake(out var client) ? client : CreateClient();

        private SftpClient CreateClient()
        {
            var methods = new List<AuthenticationMethod>();
            if (!string.IsNullOrEmpty(_options.PrivateKeyPath))
            {
                var key = string.IsNullOrEmpty(_options.PrivateKeyPassphrase)
                    ? new PrivateKeyFile(_options.PrivateKeyPath!)
                    : new PrivateKeyFile(_options.PrivateKeyPath!, _options.PrivateKeyPassphrase);
                methods.Add(new PrivateKeyAuthenticationMethod(_options.Username, key));
            }
            if (!string.IsNullOrEmpty(_options.Password))
                methods.Add(new PasswordAuthenticationMethod(_options.Username, _options.Password));

            var connection = new ConnectionInfo(_options.Host, _options.Port, _options.Username, methods.ToArray())
            {
                Timeout = _options.Timeout,
                RetryAttempts = 3
            };
            var client = new SftpClient(connection) { OperationTimeout = _options.Timeout };
            client.HostKeyReceived += (_, e) => e.CanTrust = TrustHostKey(e);
            return client;
        }

        private bool TrustHostKey(HostKeyEventArgs e)
        {
            if (_options.AllowAnyHostKey) return true;
            var expected = (_options.HostKeySha256 ?? "").Trim();
            if (expected.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) expected = expected.Substring(7);
            expected = expected.TrimEnd('=');
            var actual = (e.FingerPrintSHA256 ?? "").TrimEnd('=');
            return string.Equals(expected, actual, StringComparison.Ordinal);
        }

        private static void DisposeQuietly(SftpClient client)
        {
            try { if (client.IsConnected) client.Disconnect(); } catch { }
            try { client.Dispose(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            while (_idle.TryTake(out var client)) DisposeQuietly(client);
            _slots.Dispose();
        }
    }
}
