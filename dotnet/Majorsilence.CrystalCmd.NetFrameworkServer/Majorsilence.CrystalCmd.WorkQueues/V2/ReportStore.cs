using Majorsilence.CrystalCmd.Storage;
#if !NET48
using Microsoft.Extensions.Configuration;
#endif

namespace Majorsilence.CrystalCmd.WorkQueues.V2
{
    /// <summary>
    /// The file store v2 reports are kept in, from the same two settings on the API and on
    /// every worker: the provider (<c>filesystem</c>, <c>s3</c> or <c>sftp</c>) and its
    /// connection string. Unset, it is a folder under the temp directory, which only works
    /// when the API and the workers share one machine.
    /// </summary>
    public static class ReportStore
    {
#if NET48
        public const string ProviderSetting = "StorageProvider";
        public const string ConnectionStringSetting = "StorageConnectionString";

        public static IFileStore CreateDefault() =>
            FileStoreFactory.Create(WorkQueue.GetSetting(ProviderSetting), WorkQueue.GetSetting(ConnectionStringSetting));
#else
        public const string ProviderSetting = "Storage:Provider";
        public const string ConnectionStringSetting = "Storage:ConnectionString";

        public static IFileStore CreateDefault(IConfiguration configuration) =>
            FileStoreFactory.Create(configuration[ProviderSetting], configuration[ConnectionStringSetting]);
#endif
    }
}
