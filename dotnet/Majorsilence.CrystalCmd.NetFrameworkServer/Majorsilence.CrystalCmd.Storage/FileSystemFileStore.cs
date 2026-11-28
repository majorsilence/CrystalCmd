using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Majorsilence.CrystalCmd.Storage
{
    /// <summary>
    /// Files in a folder: a local one for a single machine, or a share every process mounts
    /// (NFS, SMB) for several. A file is written beside its final name and renamed into place
    /// when complete, so a reader never sees half of one.
    /// </summary>
    public sealed class FileSystemFileStore : IFileStore
    {
        private const int BufferSize = 1024 * 1024;
        private const string PartialSuffix = ".partial";
        private readonly string _root;

        public FileSystemFileStore(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("A root folder is required.", nameof(root));
            _root = Path.GetFullPath(root);
            Directory.CreateDirectory(_root);
        }

        public string Root => _root;

        private string PathOf(string key)
        {
            FileStoreKey.Validate(key);
            var full = Path.GetFullPath(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));
            // Validate already refuses '..'; this is the belt to its braces.
            if (!IsInsideRoot(full))
                throw new ArgumentException($"Key '{key}' resolves outside the store.", nameof(key));
            return full;
        }

        private bool IsInsideRoot(string fullPath) =>
            fullPath.StartsWith(_root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

        private string FolderOf(string prefix)
        {
            prefix = FileStoreKey.ValidatePrefix(prefix);
            return prefix.Length == 0 ? _root : PathOf(prefix);
        }

        public async Task UploadAsync(string key, Stream content, CancellationToken cancellationToken = default)
        {
            if (content == null) throw new ArgumentNullException(nameof(content));
            var path = PathOf(key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var partial = path + "." + Guid.NewGuid().ToString("N") + PartialSuffix;
            try
            {
                using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                           BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    await content.CopyToAsync(file, BufferSize, cancellationToken).ConfigureAwait(false);
                    await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                }
                ReplaceFile(partial, path);
            }
            catch
            {
                TryDelete(partial);
                throw;
            }
        }

        private static void ReplaceFile(string source, string destination)
        {
#if NETFRAMEWORK
            if (File.Exists(destination))
                File.Delete(destination);
            File.Move(source, destination);
#else
            File.Move(source, destination, overwrite: true);
#endif
        }

        public async Task DownloadAsync(string key, Stream destination, long offset = 0, long? length = null,
            CancellationToken cancellationToken = default)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            var path = PathOf(key);
            if (!File.Exists(path)) throw new FileNotFoundException($"No file in the store has key '{key}'.", key);

            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (offset > 0) file.Seek(offset, SeekOrigin.Begin);
            long remaining = length ?? long.MaxValue;
            var buffer = new byte[BufferSize];
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = await file.ReadAsync(buffer, 0, toRead, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                await destination.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                remaining -= read;
            }
        }

        public Task<FileStoreItem?> GetInfoAsync(string key, CancellationToken cancellationToken = default)
        {
            var info = new FileInfo(PathOf(key));
            return Task.FromResult(info.Exists ? new FileStoreItem(key, info.Length, info.LastWriteTimeUtc) : null);
        }

        public Task<IReadOnlyList<FileStoreItem>> ListAsync(string prefix, CancellationToken cancellationToken = default)
        {
            var folder = FolderOf(prefix);
            if (!Directory.Exists(folder)) return Task.FromResult<IReadOnlyList<FileStoreItem>>(Array.Empty<FileStoreItem>());

            var items = new List<FileStoreItem>();
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (path.EndsWith(PartialSuffix, StringComparison.Ordinal)) continue;
                var info = new FileInfo(path);
                if (!info.Exists) continue; // deleted while listing
                var key = path.Substring(_root.TrimEnd(Path.DirectorySeparatorChar).Length + 1)
                    .Replace(Path.DirectorySeparatorChar, '/');
                items.Add(new FileStoreItem(key, info.Length, info.LastWriteTimeUtc));
            }
            return Task.FromResult<IReadOnlyList<FileStoreItem>>(items.OrderBy(i => i.Key, StringComparer.Ordinal).ToList());
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
        {
            TryDelete(PathOf(key));
            return Task.CompletedTask;
        }

        public Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken = default)
        {
            var folder = FolderOf(prefix);
            if (string.Equals(folder, _root, StringComparison.Ordinal))
            {
                foreach (var dir in Directory.EnumerateDirectories(_root)) TryDeleteDirectory(dir);
                foreach (var file in Directory.EnumerateFiles(_root)) TryDelete(file);
            }
            else
            {
                TryDeleteDirectory(folder);
            }
            return Task.CompletedTask;
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
            catch (DirectoryNotFoundException) { }
        }

        public void Dispose() { }
    }
}
