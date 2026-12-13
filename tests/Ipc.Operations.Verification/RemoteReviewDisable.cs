extern alias Fixture;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Principal;
using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Application.Sportmaster;
using Ipc.Operations;
using Ipc.Platform;
using CameraRoundHarness = Fixture::CameraRoundHarness;

internal static partial class Program
{
    static OperationsServer SmEndpoint(IParcelApplication application, ParcelSnapshot snapshot)
    {
        var installation = Installation();
        return new(installation.Location.ApplicationId, installation, (IParcelPresentationSource)application, snapshot, application,
            (value, at) => SportmasterOperationsOverview.Project(value, at).ToDictionary(lane => lane.Key,
                lane => lane.Value.Select(node => new OperationsChainNode(node.Key, node.State, node.Detail)).ToArray()),
            SportmasterOperationsOverview.DeviceName);
    }

    static async Task Denied(Func<Task> action, string message)
    {
        try { await action(); }
        catch (UnauthorizedAccessException) { Check(true, message); return; }
        throw new InvalidOperationException("Expected authorization rejection: " + message);
    }

    static async Task VerifyRemoteReviewDisable()
    {
        var previous = root;
        root = Path.Combine(root, "remote-review-disable");
        Directory.CreateDirectory(root);
        using var owner = Child("server");
        try
        {
            await Ready(owner);
            await Command(owner, "maintenance-unknown");
            var installation = Installation();
            var observer = new OperationsClient(installation);
            var overview = await observer.ReadAsync(default);
            await using var control = new OperationsControlClient(installation);
            await using var rotated = new OperationsControlClient(installation);
            await control.ConnectAsync(default);
            await rotated.ConnectAsync(default);
            var remote = Remote(control);
            var replacement = Remote(rotated);
            var authority = (IWorkstationAdministration)remote;
            var replacementAuthority = (IWorkstationAdministration)replacement;
            var recovery = (ISmRemoteRecovery)remote;
            var replacementRecovery = (ISmRemoteRecovery)replacement;

            await Denied(() => recovery.DisablePositionForRemoteReviewAsync(
                new(Wire.Id(), overview.RuntimeId, "right", 0, Wire.Id(), Wire.Id(), Wire.Id()), default),
                "an ungranted pipe cannot disable a position");

            Check((await authority.EnterManagementSessionAsync(OperationsPassword))?.Authorized == true, "the initial grant is established");
            var snapshot = await ((IParcelApplication)remote).SnapshotAsync();
            var right = snapshot.Positions!.Single(position => position.Id == "right");
            var left = snapshot.Positions!.Single(position => position.Id == "left");
            var arrival = right.Arrival!;
            var target = arrival.TargetOperation ?? throw new InvalidOperationException("Missing original right-side request");
            var command = new DisableSmPositionForRemoteReview(Wire.Id(), snapshot.RuntimeId,
                right.Id, right.SupplyControl!.Revision, arrival.Generation, target, arrival.RecoveryToken!);
            var original = await ((IParcelApplication)remote).OperationAsync(target);
            Check(original is { State: ParcelState.WcsUnknown, Wcs.Attempts: 1 } && right.SupplyControl.Mode == StationPositionMode.Enabled &&
                left.SupplyControl?.Mode == StationPositionMode.Enabled, "a real unresolved request owns the enabled target position");

            var grant = await replacementAuthority.EnterManagementSessionAsync(OperationsPassword);
            Check(grant is { Authorized: true, SessionId: not null }, "a second session rotates the grant");
            await Denied(() => recovery.DisablePositionForRemoteReviewAsync(command, default), "the rotated-out authorization cannot disable the reviewed position");

            foreach (var stale in new[]
            {
                command with { RuntimeId = Guid.NewGuid() },
                command with { PositionId = left.Id },
                command with { ExpectedControlRevision = command.ExpectedControlRevision + 1 },
                command with { ExpectedGeneration = Wire.Id() },
                command with { ExpectedTargetOperation = Wire.Id() },
                command with { ExpectedTargetOperation = null },
                command with { ExpectedRecoveryToken = Wire.Id() }
            })
                Check((await replacementRecovery.DisablePositionForRemoteReviewAsync(stale, default)).Status == "Conflict",
                    "changing one review identity rejects the command without claiming its ID");
            await Command(owner, "position-unwritten");

            using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                await using var incompatible = ControlPipe(installation);
                await incompatible.ConnectAsync(budget.Token);
                await OperationsPipe.Write(incompatible, new ControlRequest(2, installation.Identity, snapshot.RuntimeId,
                    Guid.Empty, Guid.NewGuid(), OperationsControlProtocol.Open, []), budget.Token, OperationsControlProtocol.RequestBudget);
                using var rejected = new MemoryStream();
                await incompatible.CopyToAsync(rejected, budget.Token);
                Check(rejected.Length == 0, "a v2 control handshake receives no v3 session or response");
            }

            // Drop the original command connection after the independent observer
            // confirms the durable change. The normal client never sees its receipt.
            var session = (Guid)typeof(OperationsControlClient).GetField("session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(rotated)!;
            using (var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                await using var lost = ControlPipe(installation);
                await lost.ConnectAsync(budget.Token);
                await OperationsPipe.Write(lost, new ControlRequest(OperationsControlProtocol.Version, installation.Identity,
                    command.RuntimeId, session, Guid.NewGuid(), "ISmRemoteRecovery.DisablePositionForRemoteReviewAsync/1",
                    [JsonSerializer.SerializeToElement(command)], grant!.SessionId), budget.Token, OperationsControlProtocol.RequestBudget);
                await CameraRoundHarness.Until(async () =>
                    (await observer.ReadAsync(budget.Token)).Positions.Single(position => position.Id == "right").Control == "Disabled");
            }
            var retry = await replacementRecovery.DisablePositionForRemoteReviewAsync(command, default);
            var updated = await ((IParcelApplication)replacement).SnapshotAsync();
            var stopped = updated.Positions!.Single(position => position.Id == "right");
            Check(retry.Status == "Accepted" && stopped.SupplyControl is { Mode: StationPositionMode.Disabled } &&
                stopped.SupplyControl.Revision == retry.Revision && stopped.Arrival?.TargetOperation == command.ExpectedTargetOperation &&
                updated.Positions!.Single(position => position.Id == left.Id).SupplyControl == left.SupplyControl && !updated.Paused,
                "retry returns the original receipt, stops only the reviewed position and keeps the target fence");
            var retained = await ((IParcelApplication)replacement).OperationAsync(target);
            Check(retained?.Wcs?.State == StageState.Unknown && Wire.Encode(retained.Wcs.Request) == Wire.Encode(original!.Wcs!.Request),
                "stopping for review preserves the original attempt, request body and uncertain result");
            await Command(owner, "position-written-once");
            await owner.StandardInput.WriteLineAsync("stop");
            await owner.StandardInput.FlushAsync();
            await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Check(owner.ExitCode == 0, "the remote review fixture releases the owning runtime normally");
        }
        finally
        {
            if (!owner.HasExited) { owner.Kill(); await owner.WaitForExitAsync(); }
            File.WriteAllText(Path.Combine(root, "owner.log"), await ErrorText(owner));
            root = previous;
        }
    }

    static NamedPipeClientStream ControlPipe(OperationsInstallation installation) =>
        new(".", installation.PipeName + ".control", PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
}
