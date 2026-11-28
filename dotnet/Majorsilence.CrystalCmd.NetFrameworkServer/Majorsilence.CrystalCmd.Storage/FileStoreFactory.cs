using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Majorsilence.CrystalCmd.Storage
{
    /// <summary>
    /// Builds a store from a provider name and a connection string of semicolon-separated
    /// key=value pairs, so a store is configured by two settings on every process that
    /// shares it.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>filesystem</c>: <c>root=/mnt/crystalcmd</c>. A local folder, or a share every
    /// process mounts (NFS, SMB). Defaults to a folder under the temp directory.</item>
    /// <item><c>s3</c>: <c>endpoint=s3.amazonaws.com;bucket=reports;accesskey=…;secretkey=…;region=us-east-1;secure=true;pathstyle=true;partsizemb=16;createbucket=false</c>.
    /// AWS S3, MinIO or any S3-compatible store.</item>
    /// <item><c>sftp</c>: <c>host=files;port=22;username=…;password=…</c> or
    /// <c>privatekeypath=…;privatekeypassphrase=…</c>, with <c>root=/upload/crystalcmd</c>
    /// and <c>hostkeysha256=…</c> (the server's key fingerprint) or
    /// <c>allowanyhostkey=true</c> for testing.</item>
    /// </list>
    /// </remarks>
    public static class FileStoreFactory
    {
        public const string FileSystem = "filesystem";
        public const string S3 = "s3";
        public const string Sftp = "sftp";

        /// <summary>Where the filesystem store keeps files when no root is given.</summary>
        public static string DefaultFileSystemRoot =>
            Path.Combine(Path.GetTempPath(), "majorsilence", "crystalcmd-store");

        public static IFileStore Create(string? provider, string? connectionString)
        {
            var settings = Parse(connectionString);
            switch ((provider ?? string.Empty).Trim().ToLowerInvariant())
            {
                case "":
                case FileSystem:
                    return new FileSystemFileStore(Get(settings, "root") ?? DefaultFileSystemRoot);
                case S3:
                    return new S3FileStore(S3FileStoreOptions.FromSettings(settings));
                case Sftp:
                    return new SftpFileStore(SftpFileStoreOptions.FromSettings(settings));
                default:
                    throw new ArgumentException(
                        $"Unknown file store provider '{provider}'. Use {FileSystem}, {S3} or {Sftp}.", nameof(provider));
            }
        }

        /// <summary>Parses "a=1;b=2" into a case-insensitive dictionary. Values may contain '='.</summary>
        public static Dictionary<string, string> Parse(string? connectionString)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(connectionString)) return dict;
            foreach (var part in connectionString!.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int idx = part.IndexOf('=');
                if (idx <= 0) continue;
                dict[part.Substring(0, idx).Trim()] = part.Substring(idx + 1).Trim();
            }
            return dict;
        }

        internal static string? Get(Dictionary<string, string> settings, string key) =>
            settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

        internal static string Require(Dictionary<string, string> settings, string key, string provider) =>
            Get(settings, key) ?? throw new ArgumentException($"The {provider} file store needs '{key}' in its connection string.");

        internal static bool GetBool(Dictionary<string, string> settings, string key, bool defaultValue) =>
            Get(settings, key) is string v && bool.TryParse(v, out var b) ? b : defaultValue;

        internal static int GetInt(Dictionary<string, string> settings, string key, int defaultValue) =>
            Get(settings, key) is string v && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : defaultValue;
    }
}
