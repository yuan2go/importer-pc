using Ipc.Application.Sportmaster;
using Ipc.Application.Sportmaster.Desktop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class SportmasterRegression : CoreRegression
{
    [TestMethod]
    [DataRow(2999, false)]
    [DataRow(3000, true)]
    [DataRow(3001, true)]
    public void SuccessDisplayRequiresFirstVisibleFrame(int milliseconds, bool expired)
    {
        var flow = new SportmasterFlow();
        var elapsed = TimeSpan.FromMilliseconds(milliseconds);
        Assert.AreEqual(expired, flow.IsSuccessDisplayExpired(elapsed));
        // The UI was blocked for five seconds before composing its first frame.
        var due = flow.IsSuccessDisplayExpired(TimeSpan.FromSeconds(5));
        Assert.IsFalse(SupplyStationPositionViewModel.SuccessDisplayFinished(true, due, null));
        Assert.AreEqual(expired, SupplyStationPositionViewModel.SuccessDisplayFinished(true, due, elapsed));
        Assert.IsTrue(SupplyStationPositionViewModel.SuccessDisplayFinished(false, due, null),
            "A previous process's result never starts a new delivery instruction.");
    }

    [TestMethod]
    [TestCategory("Core")]
    [TestCategory("Sportmaster")]
    [DataRow("--sm-parameters")]
    [DataRow("--sm-round-lifecycle")]
    [DataRow("--sm-dispatch-resources")]
    [DataRow("--sm-camera-reconfiguration")]
    [DataRow("--sm-configuration-preferences")]
    [DataRow("--sm-single-station")]
    [DataRow("--rcs-timeout-errors")]
    [DataRow("--parameter-guidance-startup")]
    [DataRow("--station-single-camera")]
    [DataRow("--sm-built-in-only")]
    [DataRow("--sm-runtime-responsibility")]
    [DataRow("--sm-arrival-cameras-native")]
    [DataRow("--sm-arrivals")]
    [DataRow("--sm-original-frame")]
    [DataRow("--rcs-heartbeat")]
    [DataRow("--station-position-control")]
    [DataRow("--management-workspace")]
    [DataRow("--sm-automatic-rcs")]
    [DataRow("--sm-field-p1")]
    [DataRow("--read-cadence")]
    [DataRow("--snapshot-publication")]
    [DataRow("--interrupted-scan-skip")]
    [DataRow("--interrupted-commands")]
    [DataRow("--pending-round-activation")]
    [DataRow("--revoke-live-configuration")]
    [DataRow("--camera-rounds")]
    [DataRow("--manual-rcs-debug")]
    [DataRow("--work-card-current")]
    [DataRow("--history-detail-sheet")]
    [DataRow("--dual-camera-performance")]
    [DataRow("--sm-debug-requests")]
    public Task Contracts(string selector) => RunSuite(selector);
}
