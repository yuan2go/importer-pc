using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow.Desktop;
using Ipc.Application.Sportmaster.Desktop;
using Ipc.Desktop;
using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class WorkstationPageSwitchingTests
{
    const string ApplicationId = "sportmaster";
    const string Supply = WorkstationPages.SupplyStation;
    const string Tote = WorkstationPages.ToteStation;
    static ParcelConfiguration Configuration()
    {
        var reader = new DeviceBinding("reader", "manual", "reader", "1");
        return new(3, ApplicationId, "station", RunMode.Production,
            new(WeightSource.Disabled, WeightUnit.Kg, 0), reader, null, null, null,
            Topology: new([reader], [new("left", reader.DeviceId)]));
    }

    [TestMethod]
    [DataRow(Tote, Supply, Supply, Tote)]
    [DataRow(null, Supply, Tote, Supply)]
    [DataRow(null, null, Tote, Tote)]
    [DataRow(null, null, null, Supply)]
    public void ResolvesExplicitThenEffectiveThenPackage(string? cli, string? effective, string? buildDefault, string expected)
        => Assert.AreEqual(expected, BusinessDesktopCatalog.ResolveWorkstationPage(ApplicationId, cli, effective, buildDefault));

    [TestMethod]
    public void RejectsUnknownAndForeignPages()
    {
        Assert.ThrowsExactly<ArgumentException>(() => BusinessDesktopCatalog.ResolveWorkstationPage(ApplicationId, "invalid-page", Tote));
        Assert.ThrowsExactly<ArgumentException>(() => BusinessDesktopCatalog.ResolveWorkstationPage(ApplicationId, null, "classic"));
        Assert.ThrowsExactly<ArgumentException>(() => BusinessDesktopCatalog.ResolveWorkstationPage("unknown-business", Tote, null));
        Assert.AreEqual(BuildDefault(), BusinessDesktopCatalog.ResolveWorkstationPage(ApplicationId, null, null, BuildDefault()));
        static string BuildDefault() => Ipc.Application.Sportmaster.Desktop.Presentation.BuildDefaultWorkstationPage;
    }

    [TestMethod]
    public void BothLaunchPathsForwardOnlyExplicitPage()
    {
        var unpinned = DesktopLaunchOptions.Parse(["--view", "sportmaster-history"], ApplicationId);
        Assert.IsNull(unpinned.UiOverride);
        CollectionAssert.AreEqual(new[] { "--view", "sportmaster-history" }, unpinned.PresentationArguments());
        Assert.IsFalse(unpinned.OrdinaryArguments().Contains("--ui"));

        var pinned = DesktopLaunchOptions.Parse(["--ui", Tote, "--layout", "compact"], ApplicationId, recoveryChild: true);
        Assert.IsTrue(pinned.Business.RequireRecoveryReview);
        CollectionAssert.AreEqual(new[] { "--ui", Tote, "--layout", "compact" }, pinned.PresentationArguments());
        CollectionAssert.AreEqual(pinned.PresentationArguments(), pinned.OrdinaryArguments()[4..]);
    }

    [TestMethod]
    public void FieldCannotReplaceTheTechnicalPage()
    {
        var original = Configuration() with { WorkstationPage = Supply };
        var edited = original with { WorkstationPage = Tote };
        Assert.IsFalse(SmParameterOwnership.Show(SmParameterAudience.Field, nameof(edited.WorkstationPage)));
        Assert.IsTrue(SmParameterOwnership.Show(SmParameterAudience.Technical, nameof(edited.WorkstationPage)));
        Assert.AreEqual(Supply, SmParameterOwnership.ProjectCandidate(original, edited, SmParameterAudience.Field).WorkstationPage);
        Assert.AreEqual(Tote, SmParameterOwnership.ProjectCandidate(original, edited, SmParameterAudience.Technical).WorkstationPage);
    }

    [TestMethod]
    public void LegacyConfigurationOmitsPageAndKeepsFingerprint()
    {
        var original = Configuration();
        var bytes = Wire.Encode(original);
        Assert.IsFalse(bytes.Contains("WorkstationPage", StringComparison.OrdinalIgnoreCase));
        var roundTrip = Wire.Decode<ParcelConfiguration>(bytes);
        Assert.IsNull(roundTrip.WorkstationPage);
        Assert.AreEqual(bytes, Wire.Encode(roundTrip));
        Assert.AreEqual(Wire.Hash(bytes), Wire.Hash(Wire.Encode(roundTrip)));
        var edited = original with { WorkstationPage = Tote };
        Assert.IsTrue(ConfigurationActivation.RulesOnly(ApplicationId, original, null, edited));
        Assert.IsTrue(ConfigurationActivation.WorkstationPageOnly(ApplicationId, original, null, edited));
        Assert.IsFalse(ConfigurationActivation.RulesOnly(ApplicationId, original, original, edited));
        Assert.IsFalse(ConfigurationActivation.WorkstationPageOnly(ApplicationId, original, null, edited with { ReadTimeoutMs = 2500 }));
    }

    [TestMethod]
    public async Task ToteCountsDistinctAssignmentsAndExcludesPreviousSessions()
    {
        var clock = new TestClock();
        var log = new List<ToteSessionSummary>();
        using var facts = new ToteFacts();
        var controller = new LocalToteSessionController(facts.Repository, log.Add);
        controller.ContainerCode = "TOTE-001";
        controller.PlannedCount = 3;
        var left = Operation("1", "left", ParcelState.SlotResolved, clock.GetUtcNow());
        var right = Operation("2", "right", ParcelState.WcsRejected, clock.GetUtcNow());
        await facts.Refresh(controller, left, right);
        Assert.AreEqual(1, controller.DispatchedCount);
        Assert.AreEqual(ParcelState.SlotResolved, controller.LeftHistory.Single().State);
        Assert.AreEqual(ParcelState.WcsRejected, controller.RightHistory.Single().State);
        await facts.Refresh(controller, left, right with { State = ParcelState.SlotResolved });
        Assert.AreEqual(2, controller.DispatchedCount);
        Assert.AreEqual(1, controller.LeftHistory.Count);
        Assert.AreEqual(ParcelState.SlotResolved, controller.RightHistory.Single().State);
        Assert.AreEqual(controller.DispatchedCount, new[] { controller.LeftHistory, controller.RightHistory }
            .Sum(history => history.Count(item => item.State == ParcelState.SlotResolved)));
        Assert.IsTrue(controller.HasShortage);
        Assert.AreEqual(1, controller.MissingCount);
        Assert.ThrowsExactly<ArgumentException>(() => controller.ContainerCode = "TOTE\u0001");
        await controller.FinishAsync();
        Assert.AreEqual(new ToteSessionSummary(2, 3), log.Single());
        Assert.AreEqual("", controller.ContainerCode);
        Assert.IsNull(controller.PlannedCount);
        Assert.IsFalse(controller.HasShortage);
        Assert.AreEqual(0, controller.LeftHistory.Count);
        clock.Now = clock.Now.AddSeconds(1);
        controller.ContainerCode = "TOTE-002";
        await facts.Refresh(controller, left, right);
        Assert.AreEqual(0, controller.DispatchedCount);
    }

    [TestMethod]
    public async Task ToteShowsUnboxedScansWithoutCountingThemInTheNextBox()
    {
        var clock = new TestClock();
        using var facts = new ToteFacts();
        var controller = new LocalToteSessionController(facts.Repository) { PlannedCount = 3 };
        var earlierLeft = Operation("1", "left", ParcelState.SlotResolved, clock.Now);
        clock.Now = clock.Now.AddSeconds(1);
        var laterLeft = Operation("2", "left", ParcelState.SlotResolved, clock.Now);
        var earlierRight = Operation("3", "right", ParcelState.SlotResolved, clock.Now);

        await facts.Refresh(controller, earlierLeft, earlierRight);
        await facts.Refresh(controller, earlierLeft, laterLeft, earlierRight);
        CollectionAssert.AreEqual(new[] { "2", "1" }, controller.LeftHistory.Select(row => row.OperationId).ToArray());
        Assert.AreEqual("PRODUCT-2", controller.LeftHistory[0].Barcode);
        Assert.AreEqual("SLOT-01", controller.LeftHistory[0].Slot);
        Assert.AreEqual("3", controller.RightHistory.Single().OperationId);
        Assert.AreEqual(0, controller.DispatchedCount);
        Assert.IsFalse(controller.HasShortage);
        Assert.AreEqual(0, controller.MissingCount);

        clock.Now = clock.Now.AddSeconds(1);
        controller.ContainerCode = "TOTE-001";
        await facts.Refresh(controller, earlierLeft, laterLeft, earlierRight);
        Assert.AreEqual("TOTE-001", controller.ContainerCode);
        Assert.IsEmpty(controller.LeftHistory);
        Assert.IsEmpty(controller.RightHistory);
        Assert.AreEqual(0, controller.DispatchedCount);
        Assert.IsTrue(controller.HasShortage);
        Assert.AreEqual(3, controller.MissingCount);

        clock.Now = clock.Now.AddSeconds(1);
        var boxed = Operation("4", "left", ParcelState.SlotResolved, clock.Now);
        await facts.Refresh(controller, laterLeft, boxed);
        Assert.AreEqual("4", controller.LeftHistory.Single().OperationId);
        Assert.AreEqual(1, controller.DispatchedCount);
        Assert.AreEqual(2, controller.MissingCount);
        Assert.ThrowsExactly<InvalidOperationException>(() => controller.ContainerCode = "TOTE-002");
        Assert.AreEqual("TOTE-001", controller.ContainerCode);

        clock.Now = clock.Now.AddSeconds(1);
        await controller.FinishAsync();
        var next = Operation("5", "right", ParcelState.SlotResolved, clock.Now);
        await facts.Refresh(controller, boxed, next);
        Assert.IsEmpty(controller.LeftHistory);
        Assert.AreEqual("5", controller.RightHistory.Single().OperationId);
        Assert.AreEqual(0, controller.DispatchedCount);
        controller.ContainerCode = "TOTE-002";
        Assert.AreEqual("TOTE-002", controller.ContainerCode);
    }

    [TestMethod]
    public async Task ToteExcludesOperatorDebugRequests()
    {
        var clock = new TestClock();
        using var facts = new ToteFacts();
        var tote = new LocalToteSessionController(facts.Repository) { ContainerCode = "BOX" };
        var debug = Operation("test", "left", ParcelState.SlotResolved, clock.Now) with
        { OperatorDebugRequest = new("round", "tester") };
        await facts.Refresh(tote, debug);
        Assert.AreEqual(0, tote.DispatchedCount);
        Assert.IsEmpty(tote.LeftHistory);
    }

    [TestMethod]
    public async Task ToteUsesAdmissionInsteadOfWallClockOrLatestSnapshot()
    {
        var clock = new TestClock();
        using var facts = new ToteFacts();
        var tote = new LocalToteSessionController(facts.Repository) { ContainerCode = "BOX" };
        var earlier = Operation("first", "left", ParcelState.SlotResolved, clock.Now);
        clock.Now = clock.Now.AddDays(-1);
        var latest = Operation("second", "right", ParcelState.SlotResolved, clock.Now) with { ParcelCode = earlier.ParcelCode };
        facts.Write(earlier);
        await facts.Refresh(tote, latest);
        Assert.AreEqual(2, tote.DispatchedCount);
    }

    [TestMethod]
    public async Task ToteReconcilesArchivedOperationsAndRejectsLatePriorToteResults()
    {
        var root = Directory.CreateTempSubdirectory("ipc-tote-");
        try
        {
            using var repo = new ParcelRepository(root.FullName, new SportmasterFlow(), CancellationToken.None);
            var summaries = new List<ToteSessionSummary>();
            var tote = new LocalToteSessionController(repo, summaries.Add) { ContainerCode = "A" };
            var now = DateTimeOffset.UtcNow;
            var late = Production("late", "left", now);
            repo.Commit(late with { State = ParcelState.ResolvingWcs, Wcs = late.Wcs! with { State = StageState.Unknown } }, "Submitted", "");
            await tote.FinishAsync();
            tote.ContainerCode = "B";
            repo.Commit(late, "Delayed", "");
            for (var i = 0; i < 140; i++)
            {
                var op = Production("op" + i, i % 2 == 0 ? "left" : "right", now.AddDays(-1));
                repo.Commit(op, "Accepted", "");
                repo.Commit(op, "DuplicateProjection", "");
                repo.Archive([op.Id], "ResidentHistory=1");
            }
            repo.Commit(Production("operator", "left", now) with { OperatorDebugRequest = new("round", "tester") }, "Debug", "");
            repo.Commit(Production("camera", "left", now) with { DebugRequest = new("session", "round", "frame", "left", "epoch", "source", "hash", "tester") }, "Debug", "");
            // No snapshot or Dispatcher refresh between opening and settlement.
            await tote.FinishAsync();
            CollectionAssert.AreEqual(new[] { 0, 140 }, summaries.Select(x => x.DispatchedCount).ToArray());
        }
        finally { root.Delete(true); }
    }

    sealed class ToteFacts : IDisposable
    {
        readonly DirectoryInfo root = Directory.CreateTempSubdirectory("ipc-tote-facts-");
        public ParcelRepository Repository { get; }
        public ToteFacts() => Repository = new(root.FullName, new SportmasterFlow(), CancellationToken.None);
        public void Write(ParcelOperation op) => Repository.Commit(op, "Result", "");
        public async Task Refresh(LocalToteSessionController tote, params ParcelOperation[] operations)
        {
            foreach (var op in operations) Write(op);
            await tote.RefreshAsync();
        }
        public void Dispose() { Repository.Dispose(); root.Delete(true); }
    }

    static ParcelOperation Production(string id, string position, DateTimeOffset at)
    {
        var op = BareOperation(id, position, ParcelState.SlotResolved, at);
        var config = op.FrozenConfiguration with { Retention = new(ResidentHistory: 1) };
        var request = new FrozenRequest("r" + id, ApplicationId, id, op.AdmissionId, "Wcs",
            new("integration", "test", "1", "rcs", "loopback", "test", new()), "impl", "hash", "", Wire.Hash(""), at);
        return op with { FrozenConfiguration = config, ConfigurationHash = Wire.Hash(Wire.Encode(config)),
            ParcelCode = "SAME", Wcs = new(request, StageState.Accepted, 1, []) };
    }

    [TestMethod]
    public async Task EvidenceMergePreservesSelectionAndDiscardsLatePreview()
    {
        static StationDebugEvidenceControl.Row Row(int i) => new()
        {
            Frame = new(i.ToString(), "session", "left", "epoch", i, DateTimeOffset.UnixEpoch,
                2, 2, [], 0, null, null, null, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(new byte[4])), true, "", i)
        };
        var previous = Enumerable.Range(1, 500).Select(Row).Reverse().ToArray();
        var selected = previous[^1];
        var merged = StationDebugEvidenceControl.Merge(previous, Enumerable.Range(451, 200).Select(Row), selected);
        Assert.HasCount(500, merged);
        var rows = new StationDebugEvidenceControl.Rows();
        var resets = 0;
        rows.CollectionChanged += (_, e) =>
        {
            Assert.AreEqual(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, e.Action);
            resets++;
        };
        rows.Replace(merged);
        Assert.AreEqual(1, resets);
        Assert.AreSame(selected, merged[^1]);
        Assert.AreEqual(650L, merged[0].Sequence);
        Assert.AreEqual(500, merged.Select(x => x.Key).Distinct().Count());
        Assert.AreSame(previous[0], merged.Single(x => x.Sequence == 500));
        Assert.IsTrue(selected.Matches(selected.Frame!));
        Assert.IsFalse(selected.Matches(selected.Frame! with { Id = "different" }));
        Assert.IsFalse(selected.Matches(selected.Frame! with { SessionId = "different" }));
        Assert.IsFalse(selected.Matches(selected.Frame! with { DeviceId = "right" }));
        var state = new StationDebugEvidenceControl.PreviewSelection();
        var old = state.Change();
        var first = Task.Run(() => StationDebugEvidenceControl.PrepareBitmap(new(selected.Frame!, new byte[4]), selected.Frame!));
        var next = state.Change();
        var bitmap = await first;
        Assert.IsTrue(bitmap.IsFrozen);
        Assert.IsFalse(state.Current(old));
        Assert.IsTrue(state.Current(next));
        Assert.ThrowsExactly<InvalidDataException>(() => StationDebugEvidenceControl.PrepareBitmap(new(selected.Frame!, [1, 2, 3, 4]), selected.Frame!));
    }

    static ParcelOperation Operation(string id, string lane, ParcelState state, DateTimeOffset at) =>
        Production(id, lane, at) with { ParcelCode = "PRODUCT-" + id, State = state };

    static ParcelOperation BareOperation(string id, string lane, ParcelState state, DateTimeOffset at)
    {
        var config = Configuration();
        return new(id, "admission-" + id, "PRODUCT-" + id, "observation-" + id, at, "frozen",
            config, new(), config.Weight, null, state, state == ParcelState.SlotResolved ? "SLOT-01" : null,
            null, null, null, PositionId: lane);
    }

    sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
