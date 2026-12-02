using System.Text.Json;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Assembly;

public static partial class ParcelStartupServices
{
    internal static string MaintenanceFailureStatus(Exception error) => error is InstallationOutcomeUnknownException ? "Unknown" : "Failed";
    internal static bool CancellableMaintenance(string action) => action is "PlanChange" or "Install" or "InstallWithPreflight" or "RepairSystem" or
        "ReviewRollback" or "Rollback" or "SimpleUninstall" or "MediaUninstall";
    internal static (string Status, string? Error, string? Result) BoundMaintenanceTerminal(string status, string hash, string? error, string? result)
    {
        error = error is null ? null : error[..Math.Min(error.Length, 4000)];
        if (JsonSerializer.Serialize(new { Status = status, RequestSha256 = hash, Error = error, Result = result }).Length <= 65536)
            return (status, error, result);
        return ("Unknown", "维护结果超出传输预算；原完整回执保留，请核对原操作，不能重复提交。", null);
    }
}
