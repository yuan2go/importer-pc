if (args is ["--mvs-preview-pool"]) { MvsVerification.VerifyPreviewPool(); return; }
if (args is ["--mvs-pipeline"]) { await MvsVerification.VerifyPipeline(); return; }
if (args is ["--mvs-preview-scheduling"]) { MvsVerification.VerifyPreviewScheduling(); return; }
if (args is ["--mvs-shutdown"]) { await MvsVerification.VerifyInspectionShutdown(); return; }
if (args.Length > 0 && args[0] is "--mvs-list" or "--mvs-connect" or "--mvs-throughput") { Environment.ExitCode = await MvsDiagnostic.Run(args); return; }

if (args is ["--bundled-list"]) { await BundledNativeVerification.Run(); return; }
if (args is ["--mvs-self-test"]) { await MvsVerification.Run(); return; }
Console.Error.WriteLine("Use --mvs-self-test, --mvs-list, --mvs-connect, --mvs-throughput or --bundled-list.");
Environment.ExitCode = 2;
