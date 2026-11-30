using System.Diagnostics;
using System.Net.Sockets;
using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Assembly;
using Ipc.Drivers.Hikrobot.Mvs;
using Ipc.Integrations.SportmasterRcs;
using Ipc.Platform;

static partial class SportmasterRcs
{
    const string SharedCameraSerial = "FORMAL-SYNTHETIC";
    const string SharedCameraIp = "192.0.2.10";

    internal static void HoldInstallationLeases(string endpoint, string root)
    {
        using var rcs = RcsEndpointOwnership.Acquire(new(endpoint), [root]);
        using var camera = PhysicalCameraOwnership.Acquire(SharedCameraSerial, [root]);
        Console.WriteLine("LEASES HELD");
        Console.ReadLine();
    }

    public static async Task InstallationBoundaryChecks(string workspace, string root)
    {
        Directory.CreateDirectory(root);
        var original = InstallationResourceBoundary.OtherInstallationForVerification;
        var originalRoots = InstallationResourceBoundary.LeaseRootsForVerification;
        var ownRoot = Path.Combine(root, "own-leases");
        var peerRoot = Path.Combine(root, "peer-leases");
        var peer = new DeploymentLocation("sportmaster", new string('a', 40), Path.Combine(root, "peer-program"),
            Directory.CreateDirectory(Path.Combine(root, "peer-config")).FullName, Path.Combine(root, "peer-data"), "S-1-5-32-545");
        var peerSeed = Path.Combine(peer.ConfigurationDirectory, "business.json");
        await using var remote = new Peer();
        var binding = Binding(remote.Endpoint) with { Implementation = "sportmaster-rcs" };
        binding.Parameters["heartbeat-interval-ms"] = "200";
        binding.Parameters["right-bcr-code"] = "";
        var flow = new SportmasterFlow();
        var seed = flow.InitialConfiguration();
        var reader = seed.Reader with
        {
            Parameters = new(seed.Reader.Parameters!) { ["device.ip"] = SharedCameraIp, ["device.serial"] = SharedCameraSerial }
        };
        var configuration = seed with
        {
            Reader = reader, Topology = seed.Topology! with { Readers = [reader, seed.Topology.Readers[1]] },
            Wcs = binding, DeferredConnections = [seed.Topology.Readers[1].DeviceId]
        };
        File.WriteAllText(peerSeed, Wire.Encode(configuration));
        try
        {
            InstallationResourceBoundary.OtherInstallationForVerification = () => peer;
            InstallationResourceBoundary.LeaseRootsForVerification = () => [peerRoot, ownRoot];
            var launch = new BusinessLaunch(Path.Combine(root, "config"), Path.Combine(root, "data"), null, null);
            await using var maintenance = new ParcelStartupMaintenance(launch, flow, () => new ParcelCapabilityFactory(launch), () => { });
            async Task Save(ParcelConfiguration candidate)
            {
                var originalConfig = await maintenance.ReadAsync();
                var report = await maintenance.CheckAsync(candidate);
                Check(report.Checks.All(c => c.Status != "FAIL"), "peer resource evidence allows real configuration check: " + string.Join(" | ", report.Checks.Where(c => c.Status == "FAIL").Select(c => c.Reason)));
                var saved = await maintenance.RepairInitialAsync(originalConfig.ConfigurationHash, candidate, "Synthetic cross-instance lease regression");
                Check(saved.Candidate?.Wcs?.Target == binding.Target && saved.Candidate.Reader.Parameters?["device.serial"] == SharedCameraSerial,
                    "peer resource evidence allows real configuration save with the same RCS address and camera identity");
            }

            var api = new CameraRoundHarness.RoundApi(reader);
            await using (var lookup = new CameraIdentityLookup(_ => api))
            {
                Check(lookup.Read(SharedCameraIp, "mvid-native") == SharedCameraSerial && api.Creates == 0 && api.Opens == 0,
                    "the matching peer config permits actual SDK enumeration without opening a handle");
            }
            await Save(configuration);
            await using (var service = new SportmasterRcsTaskService(binding))
            {
                service.ConfigureRuntime(configuration);
                await service.StartAsync(default);
                await CameraRoundHarness.Until(async () => (await service.HealthAsync(default)).RemoteConfirmation == RemoteConnectionConfirmation.ResponseReceived);
                var request = Request(binding);
                request = request with { IntegrationRequest = service.PrepareRequest(request, 1) };
                Check((await service.RequestDestinationAsync(request, default)).BusinessAccepted == true,
                    "peer with only matching saved configuration allows actual heartbeat and dispatch");
            }

            File.WriteAllText(peerSeed, "{broken");
            await Save(configuration with { TimeoutMs = configuration.TimeoutMs + 100 });
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            start.ArgumentList.Add(typeof(SportmasterRcs).Assembly.Location);
            start.ArgumentList.Add("--hold-installation-leases");
            start.ArgumentList.Add(new UriBuilder(binding.Target) { Host = "localhost" }.Uri.AbsoluteUri);
            start.ArgumentList.Add(peerRoot);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Lease fixture did not start.");
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                Check(await child.StandardOutput.ReadLineAsync(budget.Token) == "LEASES HELD", "independent process has both OS leases");
                // A real leased RCS session still uses the loopback protocol peer. This
                // transport hook counts attempts even if a connection were rejected before POST.
                var connections = 0;
                await using var service = new SportmasterRcsTaskService(binding, async (context, token) =>
                {
                    Interlocked.Increment(ref connections);
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try { await socket.ConnectAsync(context.DnsEndPoint, token); return new NetworkStream(socket, ownsSocket: true); }
                    catch { socket.Dispose(); throw; }
                });
                service.ConfigureRuntime(configuration);
                var request = Request(binding);
                request = request with { IntegrationRequest = service.PrepareRequest(request, 2) };
                var frozen = Wire.Encode(request);
                await service.StartAsync(default);
                var health = await service.HealthAsync(default);
                Check(!health.Ready && health.ResourceInUse && health.RemoteConfirmation == RemoteConnectionConfirmation.Unconfirmed &&
                    health.Detail.Contains("另一实例", StringComparison.Ordinal), "busy RCS starts offline with a concrete reason and no remote confirmation");
                Check(await service.SendHeartbeatAsync(default) == RcsHeartbeatResult.Failed && connections == 0,
                    "manual and automatic heartbeat are refused before transport access");
                try { using var permit = await service.ReserveDispatchAsync(request, default); throw new Exception("Leased destination request was allowed"); }
                catch (RcsEndpointInUseException)
                {
                    Check(connections == 0 && service.DispatchProgress.Occupied == 0 && Wire.Encode(request) == frozen,
                        "dispatch refuses before transport or slot reservation and preserves the frozen original request");
                }
                await Save(configuration with { TimeoutMs = configuration.TimeoutMs + 200 });
                var captureApi = new CameraRoundHarness.RoundApi(reader);
                await using var camera = new MvsAcquisition(new(reader.DeviceId, reader.DeviceId, reader.Parameters!), captureApi);
                var observation = new ObservationSession(camera);
                try { await observation.StartAsync(_ => true, default); throw new Exception("Leased camera reported as ready"); }
                catch (ObservationConnectionException error) when (error.InnerException is PhysicalCameraInUseException)
                {
                    Check(observation.Health is { Health: DeviceHealth.Disconnected, ResourceInUse: true } && captureApi.Opens == 0,
                        "active camera lease is a retryable disconnection before SDK open");
                }
                await child.StandardInput.WriteLineAsync("release");
                await child.WaitForExitAsync(budget.Token);
                Check(child.ExitCode == 0, "other process disposed its leases normally");
                await CameraRoundHarness.Until(async () => (await service.HealthAsync(default)).RemoteConfirmation == RemoteConnectionConfirmation.ResponseReceived);
                Check(connections > 0 && (await service.RequestDestinationAsync(request, default)).BusinessAccepted == true &&
                    Wire.Encode(request) == frozen, "next scheduled heartbeat recovers the same client and unchanged frozen request");
                await observation.ReconnectAsync(_ => true, default);
                Check(observation.Health is { Health: DeviceHealth.Ready, ResourceInUse: false } && captureApi.Opens == 1,
                    "same camera session reconnects after cross-process release");
                await service.StopAsync(default);
                using var reacquired = RcsEndpointOwnership.Acquire(new(binding.Target), [ownRoot, peerRoot]);
                Check(true, "RCS stop drained transport and immediately released both lease roots");
            }
            finally
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
            }

            var selected = InstallationIdentity.IsTest ? Path.Combine(root, "formal.db") : InstallationIdentity.TestDataArea + @"\backups\peer.db";
            await using var deletion = new ParcelStartupMaintenance(new(Path.Combine(root, "config"), Path.Combine(root, "data"), null, null),
                new SportmasterFlow(), () => throw new Exception("Forbidden deletion must not open business ports"), () => { });
            try { await deletion.DeleteBackupSetAsync(selected, new string('b', 64), null, default); throw new Exception("Cross-instance backup deletion was allowed"); }
            catch (InvalidDataException) { Check(!File.Exists(selected + ".deleting.json"), "cross-instance backup deletion creates no deletion intent or receipt"); }
        }
        finally
        {
            InstallationResourceBoundary.OtherInstallationForVerification = original;
            InstallationResourceBoundary.LeaseRootsForVerification = originalRoots;
        }
    }
}
