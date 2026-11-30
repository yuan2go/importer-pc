namespace Ipc.Platform;

// Preserve the serial key used by already-installed clients.
public sealed class PhysicalCameraOwnership : IDisposable
{
    readonly ResourceLease lease;

    PhysicalCameraOwnership(ResourceLease lease) => this.lease = lease;

    public static IDisposable Acquire(string serial) => Acquire(serial, InstallationResourceBoundary.ResolveSharedLeaseRoots());

    internal static IDisposable Acquire(string serial, IEnumerable<string> roots) =>
        new PhysicalCameraOwnership(ResourceLease.AcrossRoots(roots, ["device:hikrobot-gige:" + serial]));

    public void Dispose() => lease.Dispose();
}
