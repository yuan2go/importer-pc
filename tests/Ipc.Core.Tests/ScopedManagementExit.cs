using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class ScopedManagementExit
{
    [TestMethod]
    public void ClosingOldWindowPreservesReplacementAuthorization()
    {
        var mode = new LocalManagementMode(Path.Combine(Path.GetTempPath(), "ipc-settings-grant-" + Wire.Id()));
        mode.ConfigurePassword("SYNTHETIC-12345"); Assert.IsTrue(mode.Enter("SYNTHETIC-12345"));
        var old = mode.Status().SessionId!;
        Assert.IsTrue(mode.Enter("SYNTHETIC-12345")); var current = mode.Status().SessionId!;
        mode.Exit(old);
        Assert.IsTrue(mode.Status().Authorized); Assert.AreEqual(current, mode.Status().SessionId);
        mode.Exit(current); Assert.IsFalse(mode.Status().Authorized);
    }
    [TestMethod]
    public void ClosingCurrentWindowCancelsWorkUsingThatAuthorization()
    {
        var mode = new LocalManagementMode(Path.Combine(Path.GetTempPath(), "ipc-settings-exit-" + Wire.Id()));
        mode.ConfigurePassword("SYNTHETIC-12345"); Assert.IsTrue(mode.Enter("SYNTHETIC-12345"));
        var original = mode.Status().SessionId!;
        var cancellation = mode.Require();
        Assert.IsFalse(cancellation.IsCancellationRequested);
        mode.Exit(original);
        Assert.IsFalse(mode.Status().Authorized);
        Assert.IsTrue(cancellation.IsCancellationRequested);
        Assert.IsTrue(mode.Enter("SYNTHETIC-12345"));
        mode.Exit(original);
        Assert.IsFalse(mode.Require().IsCancellationRequested);
        mode.Exit();
    }
}
