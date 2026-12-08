using Ipc.Platform;

namespace Ipc.Application.Contracts;

public static class WorkstationPages
{
    public const string SupplyStation = "supply-station";
    public const string ToteStation = "tote-station";
    public const string MetadataKey = "Ipc.DefaultWorkstationPage";

    public static bool IsAllowed(string page, IEnumerable<string> allowedPages) =>
        allowedPages.Contains(page, StringComparer.Ordinal);

    public static bool IsAllowed(string applicationId, string page) =>
        ProductDeploymentCatalog.Find(applicationId)?.SupportsSupplyStationPages == true &&
        page is SupplyStation or ToteStation;
}
