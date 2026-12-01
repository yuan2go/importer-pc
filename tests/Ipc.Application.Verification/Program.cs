using Ipc.Application.ParcelFlow;
using Ipc.Application.Sportmaster;
using Ipc.Platform;

Console.OutputEncoding = new System.Text.UTF8Encoding(false);
// Test-only outer bound also covers a deadlocked predicate or failed cleanup.
using var verificationWatchdog = new Timer(_ => Environment.FailFast("Verification exceeded its execution/cleanup deadline: " + string.Join(" ", args)), null,
    args.Any(a => a.Contains("installation-storage", StringComparison.Ordinal)) ? TimeSpan.FromMinutes(30) : TimeSpan.FromMinutes(3), Timeout.InfiniteTimeSpan);
// Isolated fixtures do not provision or replace the workstation's machine policy.
// A fixed local area still coordinates independent fixture processes for the same backup path.
ParcelRecovery.BackupSetLeaseRoot = () => Path.Combine(Path.GetTempPath(), "ipc-verification-backup-leases");
if (args.FirstOrDefault() == "--ordinary-start-child") { OrdinaryRuntimeStartup.Child(args); return; }
if (args is ["--hold-installation-leases", var endpoint, var leaseRoot]) { SportmasterRcs.HoldInstallationLeases(endpoint, leaseRoot); return; }
if (args.FirstOrDefault() == "--installation-storage-helper") { await InstallerStorageMatrix.Helper(args); return; }
if (args.FirstOrDefault() == "--installation-storage-ordinary-child") { InstallerStorageMatrix.OrdinaryChild(args); return; }
if (args.FirstOrDefault() == "--action" && args.ElementAtOrDefault(1) == "verify-analysis-backup")
{
    try { Console.WriteLine(Wire.Encode(ParcelRecovery.InspectAnalysisBackup(args[3], new SportmasterFlow()))); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 2; }
    return;
}
try { VerificationArguments.Require(args); }
catch (ArgumentException error) { Console.Error.WriteLine(error.Message); Environment.ExitCode = 2; return; }
var workspace = Path.GetFullPath(args.FirstOrDefault() ?? ".");
var root = args.Contains("--management-mode") ? Path.Combine(workspace, ".artifacts", "operator-admin-" + Wire.Id()) : Path.Combine(Path.GetTempPath(), "ipc17-verification-" + Wire.Id());
InstallationResourceBoundary.LeaseRootsForVerification = () => [Path.Combine(root, "device-leases")];
if (Environment.GetEnvironmentVariable("IPC_VERIFICATION_WITHOUT_VENDOR_RUNTIME") == "1")
    WindowsStoragePaths.UserRootForVerification = () => Path.Combine(root, "synthetic-windows-user");
if (args.Contains("--platform-custody-isolation"))
{
    await CustodyAndIsolationChecks.Run(workspace, root);
    return;
}
if (args.Contains("--camera-acquisition-boundaries"))
{
    await AcquisitionBoundaryChecks.Run(workspace, root);
    return;
}
if (args.Contains("--mvs-presence")) { await MvsPresenceChecks.Run(workspace, root); return; }
if (args.Contains("--sm-single-station")) { await SmSingleStationChecks.Run(workspace, root); return; }
if (args.Contains("--sm-field-p1")) { await SmFieldReadiness.Run(workspace, root); return; }
if (args.Contains("--sm-arrival-cameras-software")) { await Ipc.Verification.SmArrivalCameraChecks.Run(workspace, root, native: false); return; }
if (args.Contains("--sm-arrival-cameras-native")) { await Ipc.Verification.SmArrivalCameraChecks.Run(workspace, root, native: true); return; }
if (args.Contains("--sm-arrivals"))
{
    await Ipc.Verification.SmArrivalChecks.Run(workspace, root);
    await RcsArrivalContinuityChecks.Run(workspace, Path.Combine(root, "camera-confirmation"));
    return;
}
if (args.Contains("--sm-round-lifecycle"))
{
    await Ipc.Verification.SmRoundLifecycle.Run(workspace, Path.Combine(root, "sm-round-lifecycle"));
    await SmInductionGuards.Removal(workspace, Path.Combine(root, "removal"));
    await RepeatedPlacementChecks.Run(workspace, Path.Combine(root, "same-placement"));
    return;
}
if (args.Contains("--sm-dispatch-resources"))
{
    await SmDispatchResources.Run(workspace, Path.Combine(root, "sm-dispatch-resources"));
    await SmInductionGuards.Dispatch(workspace, Path.Combine(root, "dispatch"));
    return;
}
// Backup custody rejects link ancestors; macOS temp is exposed through /var.
if (OperatingSystem.IsMacOS() && root.StartsWith("/var/", StringComparison.Ordinal)) root = "/private" + root;
Directory.CreateDirectory(root);
if (args.Contains("--startup-camera-dependencies")) { StartupCameraDependencies.Run(root); return; }
if (args.Contains("--backup-set-delivery"))
{
    await BackupSetDeliveryChecks.Run(workspace, Path.Combine(root, "backup-set-delivery"));
    await BackupOwnershipChecks.BackupOwnership(workspace, Path.Combine(root, "backup-ownership"));
    await BackupOwnershipChecks.BackupFences(workspace, Path.Combine(root, "backup-fences"));
    return;
}
if (args.Contains("--installation-resource-boundary")) { await SportmasterRcs.InstallationBoundaryChecks(workspace, root); return; }
if (args.Contains("--backup-consistency")) { await BackupConsistency.Run(workspace, root); return; }
if (args.Contains("--stability-analysis")) { await StabilityAnalysis.Run(workspace, root); return; }
if (args.Contains("--sm-debug-requests"))
{
    await DebugRequestChecks.Run(workspace, root);
    return;
}
if (args.Contains("--installer-storage-checks")) { InstallerStorageChecks.Run(root); return; }
if (args.Contains("--installer-storage-matrix"))
{
    try { var i = Array.IndexOf(args, "--installer-storage-matrix"); await InstallerStorageMatrix.Start(args[i + 1], args[i + 2]); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 2; }
    return;
}
if (args.Contains("--installer-storage-matrix-direct"))
{
    try { var i = Array.IndexOf(args, "--installer-storage-matrix-direct"); InstallerStorageMatrix.Run(args[i + 1], args[i + 2], args.Contains("--fresh-d-only")); }
    catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 2; }
    return;
}
if (args.Contains("--runtime-identity-boundary")) { await RuntimeIdentityBoundary.Run(root); return; }
if (args.Contains("--ordinary-runtime-startup")) { OrdinaryRuntimeStartup.Run(root); return; }
if (args.Contains("--maintenance-launch-fence")) { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows named-pipe boundary required"); await MaintenanceLaunchFence.Run(); return; }
if (args.Contains("--management-status-ownership")) { await StabilityRemediation.OwnedManagementStatus(workspace, root); return; }
if (args.Contains("--state-journal")) { await StateJournalChecks.Run(workspace, root); return; }
if (args.Contains("--read-cadence")) { await ReadCadenceChecks.Run(workspace, root); return; }
if (args.Contains("--interrupted-scan-skip")) { await InterruptedScanSkipChecks.Run(workspace, root); return; }
if (args.Contains("--management-workspace")) { await ManagementWorkspaceChecks.Run(workspace, root); return; }
if (args.Contains("--station-position-control")) { await StationPositionControlChecks.Run(workspace, root); return; }
if (args.Contains("--manual-rcs-debug")) { await ManualRcsDebugChecks.Run(workspace, root); return; }
if (args.Contains("--camera-rounds")) { await CameraRoundChecks.Run(workspace, root); return; }
if (args.Contains("--camera-chain-reliability")) { await CameraChainReliability.Run(workspace, root); return; }
if (args.Contains("--camera-acquisition"))
{
    await ReaderFeedbackChecks.Run(workspace, Path.Combine(root, "reader-feedback"));
    await ReaderRobustnessChecks.Run(workspace, Path.Combine(root, "reader-robustness"));
    return;
}
if (args.Contains("--sm-automatic-rcs")) { await SportmasterRcs.AutomaticRcs(workspace, root); return; }
if (args.Contains("--installation-configuration")) { InstallationConfigurationChecks.Run(root); return; }
if (args.Contains("--industrial-lifecycle")) { IndustrialLifecycle.Run(root); return; }
if (args.Contains("--industrial-rollback")) { await IndustrialRollback.Run(workspace, root); return; }
if (args.Contains("--industrial-version-pruning")) { await IndustrialVersionPruning.Run(workspace, root); return; }
if (args.Contains("--permanent-data-deletion"))
{
    await PermanentDeletionChecks.Run(workspace, root);
    return;
}
if (args.Contains("--uninstall-data-boundary")) { await UninstallDataBoundary.Run(root); return; }
if (args.Contains("--uninstall-assets")) { await UninstallAssetsChecks.Run(root); return; }
if (args.Contains("--industrial-opaque-removal")) { await IndustrialOpaqueRemoval.Run(workspace, root); return; }
if (args.Contains("--industrial-quiet-deployment")) { IndustrialQuietDeployment.Run(root); return; }
if (args.Contains("--industrial-diagnostics")) { await IndustrialDiagnostics.Run(workspace, root); return; }
if (args.Contains("--industrial-recovery")) { IndustrialRecovery.Run(root); return; }
if (args.Contains("--lifecycle-restore")) { await LifecycleRestore.Run(workspace, root); return; }
if (args.Contains("--sm-runtime-responsibility")) { await SmRuntimeResponsibility.Run(workspace, root); return; }
if (args.Contains("--multi-business-composition")) { await MultiBusinessComposition.Run(root); return; }
if (args.Contains("--capability-registry-duplicate-modules")) { CapabilityRegistryChecks.DuplicateModules(); return; }
if (args.Contains("--capability-registry-refuse-external-package")) { await CapabilityRegistryChecks.RefuseExternalPackage(workspace, root); return; }
if (args.Contains("--capability-registry-routing")) { await CapabilityRegistryChecks.Routing(workspace, root); return; }
if (args.Contains("--capability-registry-discovery")) { await CapabilityRegistryChecks.Discovery(root); return; }
if (args.Contains("--capability-registry-live")) { await CapabilityRegistryChecks.Live(workspace, root); return; }
if (args.Contains("--rcs-component-binding")) { await SportmasterRcs.ComponentBindingChecks(workspace); return; }
if (args.Contains("--rcs-component-dispatch")) { await SportmasterRcs.ComponentDispatchChecks(); return; }
if (args.Contains("--sm-camera-reconfiguration"))
{
    await LiveDeviceCleanup.Run(workspace, Path.Combine(root, "reconfiguration"));
    await CameraReconfigurationChecks.Run(workspace, Path.Combine(root, "reconfiguration"));
    await CameraReplacementGuards.LiveDevices(workspace, Path.Combine(root, "live-devices"));
    return;
}
if (args.Contains("--mvs-stop-reconnect")) { await MvsStopReconnect.Run(); return; }
if (args.Contains("--camera-telemetry")) { await MvsStillFrames.VerifyTelemetry(); return; }
if (args.Contains("--mvs-still-frames")) { await MvsStillFrames.Run(); return; }
if (args.Contains("--log-readable")) { LogReadable.Run(); await OperatorAdministration.VerifySelectionRelease(root); return; }
if (args.Contains("--work-card-current")) { await WorkCardCurrent.Run(workspace, root); return; }
if (args.Contains("--history-detail-sheet")) { HistoryDetailSheet.Run(workspace); return; }
if (args.Contains("--installation-receipts"))
{
    InstallationReceiptChecks.Run(root);
    return;
}
if (args.Contains("--sm-configuration-preferences"))
{
    await FirstConfigurationChecks.Run();
    await ConfigurationAndPreferences.EditorIdentity(workspace, Path.Combine(root, "editor"));
    await ConfigurationAndPreferences.Templates(workspace, Path.Combine(root, "templates"));
    await ConfigurationAndPreferences.Preferences(workspace, Path.Combine(root, "preferences"));
    return;
}
if (args.Contains("--dual-camera-performance")) { await DualCameraPerformance.Run(workspace, root); return; }
if (args.Contains("--sm-original-frame")) { await SportmasterRcs.OriginalFrameChecks(workspace, root); return; }
if (args.Contains("--mvs-latency")) { SportmasterRcs.MvsLatency(args); return; }
if (args.Contains("--mvid-runtime-probe")) { await MvidReader.ProbeRuntime(); return; }
if (args.Contains("--mvid-reader")) { await MvidReader.Run(workspace, root); return; }
if (args.Contains("--tilted-decode")) { TiltedDecode.Run(); return; }
if (args.Contains("--mvs-software-flow")) { await SportmasterRcs.MvsSoftwareFlow(workspace, root, args); return; }
if (args.Contains("--mvs-offline-activation")) { await SportmasterRcs.MvsOfflineActivation(workspace, root); return; }
if (args.Contains("--mvs-network-reconnect")) { await MvsNetworkReconnect.Run(workspace, root); return; }
if (args.Contains("--sm-built-in-only")) { await SportmasterRcs.BuiltInOnly(workspace, root, args); return; }
if (args.Contains("--station-single-camera")) { await SportmasterRcs.SingleCamera(workspace, root); return; }
if (args.Contains("--hikrobot-sdk-contracts"))
{
    SportmasterRcs.MvsContrastChecks();
    await HikrobotHardening.Run(workspace, root);
    return;
}
if (args.Contains("--storage-schema-only")) { await StorageBaseline.Run(workspace, root); return; }
Console.WriteLine("EvidenceRoot=" + root);
if (args.Contains("--parameter-guidance-startup")) { await ParameterGuidanceStartup.Run(workspace, root); return; }
if (args.Contains("--win11-stability")) { await StabilityRemediation.Run(workspace, root); return; }
if (args.Contains("--management-mode")) { await OperatorAdministration.Run(workspace, root); return; }
if (args.Contains("--sm-parameters")) { await SmParameters.Run(workspace, root); return; }
if (args.Contains("--parameter-refactor")) { await ParameterRefactor.Run(workspace, root); await ParameterInheritance.Run(workspace, root); return; }
if (args.Contains("--installer-options")) { if (args.Contains("--expected-acp")) InstallerOptions.RequireCodePage(args[Array.IndexOf(args, "--expected-acp") + 1]); InstallerOptions.Run(root); return; }
if (args.Contains("--shortcut-lifecycle")) { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(); if (args.Contains("--expected-acp")) InstallerOptions.RequireCodePage(args[Array.IndexOf(args, "--expected-acp") + 1]); ShortcutLifecycle.Run(root); return; }

if (args.Contains("--rcs-heartbeat")) { await SportmasterRcs.HeartbeatChecks(workspace); return; }
if (args.Contains("--rcs-timeout-errors")) { await SportmasterRcs.TimeoutErrorChecks(workspace, root); return; }
if (args.Contains("--sportmaster-rcs")) { await SportmasterRcs.ProtocolChecks(workspace); return; }

if (args.Contains("--acquisition-lifecycle")) { await AcquisitionLifecycle.Run(workspace, root); return; }
var unsupported = args.Skip(1).FirstOrDefault() ?? args.FirstOrDefault(a => a.StartsWith("--", StringComparison.Ordinal));
Console.Error.WriteLine(unsupported is null ? "Specify a verification selector." : "Unsupported verification selector: " + unsupported);
Environment.ExitCode = 2;
