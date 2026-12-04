if (args is ["--mvs-preview-pool"]) { MvsVerification.VerifyPreviewPool(); return; }
if (args is ["--mvs-pipeline"]) { await MvsVerification.VerifyPipeline(); return; }
if (args is ["--mvs-preview-scheduling"]) { MvsVerification.VerifyPreviewScheduling(); return; }
if (args is ["--mvs-shutdown"]) { await MvsVerification.VerifyInspectionShutdown(); return; }

if (args is ["--bundled-list"]) { await BundledNativeVerification.Run(); return; }
if (args is ["--mvs-self-test"]) { await MvsVerification.Run(); return; }
Console.Error.WriteLine("Use --mvs-self-test, or --bundled-list.");
Environment.ExitCode = 2;
