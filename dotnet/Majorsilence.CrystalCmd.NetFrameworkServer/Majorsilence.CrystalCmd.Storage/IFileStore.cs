using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Majorsilence.CrystalCmd.Storage
{
    /// <summary>
    /// A place to keep files by key, shared by every API instance and worker that is given
    /// the same configuration. Keys are relative, '/'-separated paths (see
    /// <see cref="FileStoreKey"/>). Every operation streams: no implementation holds a whole
    /// file in memory, so files of any size can pass through.
    /// </summary>
    /// <remarks>
    /// This interface and its providers are duplicated in the Fileupload repository
    /// (FileUpload/Storage). A fix or improvement made here belongs there too.
    /// </remarks>
    public interface IFileStore : IDisposable
    {
        /// <summary>
        /// Writes <paramref name="content"/> to <paramref name="key"/>, replacing any file
        /// already there. The file becomes visible under its key only once it is complete.
        /// </summary>
        Task UploadAsync(string key, Stream content, CancellationToken cancellationToken = default);

        /// <summary>
        /// Copies the file at <paramref name="key"/> into <paramref name="destination"/>,
        /// starting at <paramref name="offset"/> and copying <paramref name="length"/> bytes,
        /// or to the end when null. A transfer interrupted part way is resumed from where it
        /// stopped where the provider can.
        /// </summary>
        /// <exception cref="FileNotFoundException">No file has that key.</exception>
        Task DownloadAsync(string key, Stream destination, long offset = 0, long? length = null,
            CancellationToken cancellationToken = default);

        /// <summary>The file's size and modification time, or null when there is none.</summary>
        Task<FileStoreItem?> GetInfoAsync(string key, CancellationToken cancellationToken = default);

        /// <summary>
        /// Every file whose key is under the folder <paramref name="prefix"/>, at any depth.
        /// An empty prefix lists the whole store.
        /// </summary>
        Task<IReadOnlyList<FileStoreItem>> ListAsync(string prefix, CancellationToken cancellationToken = default);

        /// <summary>Deletes the file; a key with no file is not an error.</summary>
        Task DeleteAsync(string key, CancellationToken cancellationToken = default);

        /// <summary>Deletes every file under the folder <paramref name="prefix"/>.</summary>
        Task DeletePrefixAsync(string prefix, CancellationToken cancellationToken = default);
    }

    /// <summary>A file in a store.</summary>
    public sealed class FileStoreItem
    {
        public FileStoreItem(string key, long size, DateTime lastModifiedUtc)
        {
            Key = key ?? throw new ArgumentNullException(nameof(key));
            Size = size;
            LastModifiedUtc = lastModifiedUtc;
        }

        public string Key { get; }
        public long Size { get; }
        public DateTime LastModifiedUtc { get; }

        public override string ToString() => $"{Key} ({Size} bytes, {LastModifiedUtc:o})";
    }

    /// <summary>
    /// The rules every key follows, whatever the provider, so a key cannot climb out of the
    /// store's root or mean different things to different backends.
    /// </summary>
    public static class FileStoreKey
    {
        /// <summary>
        /// Throws unless <paramref name="key"/> is a relative path of non-empty segments
        /// separated by '/', with no '.' or '..' segment, no backslash, no control character
        /// and no ':' (a drive or alternate stream on Windows).
        /// </summary>
        public static string Validate(string key)
        {
            if (string.IsNullOrEmpty(key))
                throw new ArgumentException("A file store key cannot be empty.", nameof(key));
            if (key.Length > 1024)
                throw new ArgumentException("A file store key cannot be longer than 1024 characters.", nameof(key));
            if (key[0] == '/' || key[key.Length - 1] == '/')
                throw new ArgumentException($"A file store key cannot start or end with '/': '{key}'.", nameof(key));
            foreach (char c in key)
            {
                if (c == '\\' || c == ':' || char.IsControl(c))
                    throw new ArgumentException($"A file store key cannot contain '\\', ':' or control characters: '{key}'.", nameof(key));
            }
            foreach (var segment in key.Split('/'))
            {
                if (segment.Length == 0 || segment == "." || segment == "..")
                    throw new ArgumentException($"A file store key cannot have empty, '.' or '..' segments: '{key}'.", nameof(key));
            }
            return key;
        }

        /// <summary>
        /// A folder prefix in the form keys use, with no trailing '/'. Empty means the whole
        /// store.
        /// </summary>
        public static string ValidatePrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix)) return string.Empty;
            return Validate(prefix.TrimEnd('/'));
        }

        public static string Combine(params string[] segments) => string.Join("/", segments);
    }
}
