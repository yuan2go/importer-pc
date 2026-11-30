namespace Ipc.Platform;

public sealed class PhysicalCameraInUseException(IOException inner)
    : IOException("相机正被本机另一实例占用，关闭另一实例后将自动重连。", inner);

// Preserve the serial key used by already-installed clients.
public sealed class PhysicalCameraOwnership : IDisposable
{
    readonly ResourceLease lease;

    PhysicalCameraOwnership(ResourceLease lease) => this.lease = lease;

    public static IDisposable Acquire(string serial) => Acquire(serial, InstallationResourceBoundary.ResolveSharedLeaseRoots());

    internal static IDisposable Acquire(string serial, IEnumerable<string> roots)
    {
        try { return new PhysicalCameraOwnership(ResourceLease.AcrossRoots(roots, ["device:hikrobot-gige:" + serial])); }
        catch (IOException error) when (ResourceLease.IsSharingConflict(error)) { throw new PhysicalCameraInUseException(error); }
    }

    public void Dispose() => lease.Dispose();
}
