using Ipc.Platform;

if (args.FirstOrDefault() == "--clean-storage-defaults")
{
    CleanStorageBootstrap.VerifyUnregisteredDefaults(); return;
}
if (args.FirstOrDefault() == "--initialize-isolated-ci-storage")
{
    CleanStorageBootstrap.InitializeIsolatedCiStorage(); return;
}

if (args.FirstOrDefault() is "--clean-storage-bootstrap" or "--clean-storage-bootstrap-elevated")
{
    CleanStorageBootstrap.Run(args[0].EndsWith("-elevated", StringComparison.Ordinal)); return;
}
if (args.FirstOrDefault() == "--commercial-removal")
{
    CommercialRemovalVerification.Run(Path.Combine(Path.GetTempPath(), "ipc-removal-" + Wire.Id()));
    return;
}
if (args.FirstOrDefault() == "--installed-lifecycle-windows")
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Actual Windows installation verification required");
    InstalledLifecycleWindows.Run(); return;
}
if (args.FirstOrDefault() == "--lifecycle-ordinary-child")
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    InstalledLifecycleWindows.Child(args); return;
}
if (args is ["--help"])
{
    Console.WriteLine("""
        Usage: dotnet Ipc.Verification.dll <selector>
          --clean-storage-defaults          Read-only unregistered Windows storage defaults
          --initialize-isolated-ci-storage  Protected storage for a disposable Windows CI runner
          --clean-storage-bootstrap         Storage bootstrap under an ordinary Windows token
          --clean-storage-bootstrap-elevated Storage bootstrap under an elevated Windows token
          --commercial-removal              Uninstall inventory and retained-data safety
          --installed-lifecycle-windows     Protected install, update, rollback and uninstall
        """);
    return;
}
Console.Error.WriteLine("Specify one installation verification selector. Use --help for available checks.");
Environment.ExitCode = 2;
