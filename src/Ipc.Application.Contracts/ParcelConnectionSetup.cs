namespace Ipc.Application.Contracts;

// Explicit unconfigured connections, never a simulation mode or successful fallback.
public static class ParcelConnectionSetup
{
    public static bool IsDeferred(ParcelConfiguration c, string identity) => c.DeferredConnections?.Contains(identity, StringComparer.Ordinal) == true;
    public static bool BlocksWork(ParcelConfiguration c, bool supportsDeferredConnections)
    {
        if (c.DeferredConnections is not { Length: > 0 }) return false;
        if (!supportsDeferredConnections) return true;
        return c.Wcs is null || IsDeferred(c, c.Wcs.InstanceId);
    }
    public static bool HasActiveConnections(ParcelConfiguration c) => ParcelBindings.Readers(c).Any(r => !IsDeferred(c, r.DeviceId)) ||
        ParcelBindings.Bound(c).Any(b => !IsDeferred(c, b.InstanceId));
    public static string[] Validate(ParcelConfiguration c, bool supportsDeferredConnections)
    {
        if (c.DeferredConnections is not { Length: > 0 } pending) return [];
        var allowed = ParcelBindings.Readers(c).Select(r => r.DeviceId).Concat(c.Wcs is { } w ? new[] { w.InstanceId } : []).ToHashSet(StringComparer.Ordinal);
        return !supportsDeferredConnections || pending.Length > 3 || pending.Distinct(StringComparer.Ordinal).Count() != pending.Length || pending.Any(x => x is null || !allowed.Contains(x))
            ? ["延后配置只适用于已声明的相机和上游服务连接，连接身份须有效且不得重复。"] : [];
    }
}
