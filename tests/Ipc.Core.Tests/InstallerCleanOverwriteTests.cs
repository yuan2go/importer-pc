using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class InstallerCleanOverwriteTests
{
    [TestMethod]
    public void CleanOverwriteIsExplicitAndIncompatibleWithRepairAndUninstall()
    {
        var data = Path.GetFullPath("clean-station");
        var ordinary = InstallerCommandLine.Parse(["/quiet", "/dataroot=" + data]);
        var clean = InstallerCommandLine.Parse(["/quiet", "/clean-overwrite", "/dataroot=" + data]);
        Assert.IsFalse(ordinary.CleanOverwrite);
        Assert.IsTrue(clean.CleanOverwrite);
        Assert.AreEqual("Install", clean.Action);
        Assert.AreEqual(data, clean.DataRoot);
        foreach (var arguments in new[]
        {
            new[] { "/quiet", "/repair", "/clean-overwrite" },
            new[] { "/quiet", "/clean-overwrite", "/uninstall" },
            new[] { "/quiet", "/clean-overwrite=true" },
            new[] { "/clean-overwrite" }
        })
            Assert.ThrowsExactly<ArgumentException>(() => InstallerCommandLine.Parse(arguments));
    }
}
