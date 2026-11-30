using System.Net;

namespace Ipc.Platform;

public sealed class RcsEndpointInUseException(IOException inner)
    : IOException("RCS 正被本机另一实例占用，关闭另一实例后将自动恢复连接。", inner);

public sealed class RcsEndpointOwnership : IDisposable
{
    readonly ResourceLease lease;

    RcsEndpointOwnership(ResourceLease lease) => this.lease = lease;

    public static IDisposable Acquire(Uri endpoint, IEnumerable<IPAddress>? resolvedAddresses = null) =>
        Acquire(endpoint, InstallationResourceBoundary.ResolveSharedLeaseRoots(), resolvedAddresses);

    internal static IDisposable Acquire(Uri endpoint, IEnumerable<string> roots, IEnumerable<IPAddress>? resolvedAddresses = null)
    {
        var host = endpoint.IdnHost.ToLowerInvariant();
        var addresses = resolvedAddresses ?? [];
        if (IPAddress.TryParse(host, out var literal)) addresses = addresses.Append(literal);
        if (host is "localhost" or "localhost.") addresses = addresses.Concat([IPAddress.Loopback, IPAddress.IPv6Loopback]);
        var keys = addresses.Select(ip => $"rcs:ip:{ip.MapToIPv6()}:{endpoint.Port}")
            .Prepend($"rcs:endpoint:{host}:{endpoint.Port}");
        try { return new RcsEndpointOwnership(ResourceLease.AcrossRoots(roots, keys)); }
        catch (IOException error) when (ResourceLease.IsSharingConflict(error)) { throw new RcsEndpointInUseException(error); }
    }

    public void Dispose() => lease.Dispose();
}
