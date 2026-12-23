using System;
using System.Reflection;

namespace Majorsilence.CrystalCmd.Testcontainers
{
    /// <summary>What <see cref="CrystalCmdContainers"/> runs. The defaults suit most tests.</summary>
    public sealed class CrystalCmdOptions
    {
        /// <summary>
        /// The CrystalCmd release this package was built with, and the version of the images it
        /// runs by default.
        /// </summary>
        public static string Version { get; } = ReadVersion();

        /// <summary>The API image. It must be newer than 2.0.13, the last release without routing.</summary>
        public string ApiImage { get; set; } =
            $"majorsilence/dotnet_framework_wine_crystalcmd_apionly:{Version}-ubuntu";

        /// <summary>The Majorsilence.Crystal worker image.</summary>
        public string WorkerImage { get; set; } =
            $"majorsilence/crystalcmd_rptengine_workeronly:{Version}-ubuntu";

        /// <summary>The image of the database that holds the work queue.</summary>
        public string PostgreSqlImage { get; set; } = "postgres:16-alpine";

        /// <summary>
        /// The culture dates and numbers format in, as a Linux locale such as <c>en_CA.UTF-8</c>.
        /// Null keeps the worker image's own, <c>en_US.UTF-8</c>.
        /// </summary>
        public string? Culture { get; set; }

        /// <summary>How long each container may take to become ready, after its image is pulled.</summary>
        public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromMinutes(2);

        private static string ReadVersion()
        {
            // The informational version is the package's, with "+<commit>" after it.
            var version = typeof(CrystalCmdOptions).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
            return version.Split('+')[0];
        }
    }
}
