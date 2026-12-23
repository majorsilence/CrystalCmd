using Majorsilence.CrystalCmd.Testcontainers;

namespace Majorsilence.CrystalCmd.Testcontainers.Tests;

public class CrystalCmdOptionsTests
{
    [Test]
    public void Default_images_are_the_packages_own_version()
    {
        // build.sh pushes these tags; one that changes here has to change there.
        var version = typeof(CrystalCmdOptions).Assembly.GetName().Version!.ToString(3);
        var options = new CrystalCmdOptions();

        Assert.Multiple(() =>
        {
            Assert.That(options.ApiImage, Is.EqualTo($"majorsilence/dotnet_framework_wine_crystalcmd_apionly:{version}-ubuntu"));
            Assert.That(options.WorkerImage, Is.EqualTo($"majorsilence/crystalcmd_rptengine_workeronly:{version}-ubuntu"));
        });
    }
}
