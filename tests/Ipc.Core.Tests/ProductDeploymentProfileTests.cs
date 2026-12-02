using Ipc.Operations;
using Ipc.Platform;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ipc.Core.Tests;

[TestClass]
public sealed class ProductDeploymentProfileTests
{
    [TestMethod]
    [DataRow("sportmaster", true, true, true)]
    public void RegisteredProductsDeclareExistingDeploymentCapabilities(string id, bool workstation, bool managed, bool shortcuts)
    {
        var profile = ProductDeploymentCatalog.Require(id);
        Assert.AreEqual(id, profile.ApplicationId);
        Assert.AreEqual(workstation ? InstallationIdentity.DisplayName : "菜鸟供包台 · " + id, profile.DisplayName);
        Assert.AreEqual(shortcuts, profile.SupportsWindowsShortcuts);
        Assert.AreEqual(managed, profile.UsesProtectedManagementPassword);
        Assert.AreEqual(managed, profile.UsesRecoveryEntry);
        Assert.AreEqual(workstation, profile.UseDualProgramShortcuts);
        Assert.AreEqual(workstation, profile.SupportsAutoStart);
        Assert.AreEqual(workstation, profile.UsesStrictWindowsStorage);
        Assert.AreEqual(workstation, profile.UsesProgramUseLock);
        Assert.AreEqual(workstation, profile.RequiresBundledCameraDependencies);
        Assert.AreEqual(workstation, profile.RequiresBundledMvidVcRuntime);
        Assert.AreEqual(workstation, profile.SupportsStandaloneOperationsTool);
        Assert.AreEqual(workstation, profile.PreservesInstallationConfiguration);
        Assert.AreEqual(workstation, profile.UsesInlineInstallationReview);
        Assert.AreEqual(workstation ? "1.0.0" : null, profile.MissingReleaseRepairVersion);
        Assert.AreEqual(workstation, profile.AllowsSameVersionRollback("1.0.0", "1.0.0"));
        Assert.IsFalse(profile.AllowsSameVersionRollback("1.0.0", "1.0.1"));
        Assert.IsFalse(profile.AllowsSameVersionRollback("1.0.1", "1.0.1"));
    }

    [TestMethod]
    public void ProductListsContainOnlyDeclaredIds()
    {
        CollectionAssert.AreEqual(new[] { "sportmaster" }, ProductDeploymentCatalog.RegisteredIds.ToArray());
        CollectionAssert.AreEqual(new[] { "sportmaster" }, ProductDeploymentCatalog.KnownManagedIds.ToArray());
        CollectionAssert.AreEqual(new[] { "sportmaster" }, ProductDeploymentCatalog.CameraDependencyProducts.ToArray());
        CollectionAssert.AreEqual(new[] { "sportmaster" }, ProductDeploymentCatalog.OperationsEnabledProducts.ToArray());
    }

    [TestMethod]
    public void HistoricalRestoreKeyIsReadWithoutRelaxingOtherRegistrationKeys()
    {
        var location = Location("sportmaster");
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(Wire.Encode(location))!.AsObject();
        legacy["RestoreHandoffHash"] = new string('f', 64);
        var read = Wire.Decode<DeploymentLocation>(legacy.ToJsonString());
        Assert.AreEqual(location, read);
        Assert.IsFalse(Wire.Encode(read).Contains("RestoreHandoffHash", StringComparison.Ordinal));

        legacy["UnexpectedKey"] = true;
        Assert.ThrowsExactly<System.Text.Json.JsonException>(() => Wire.Decode<DeploymentLocation>(legacy.ToJsonString()));
    }

    [TestMethod]
    [DataRow("unknown-product")]
    [DataRow("Sportmaster")]
    [DataRow("../sportmaster")]
    public void UnknownProductHasNoProfile(string id)
    {
        Assert.IsNull(ProductDeploymentCatalog.Find(id));
        Assert.ThrowsExactly<NotSupportedException>(() => ProductDeploymentCatalog.Require(id));
    }

    [TestMethod]
    [DataRow("unknown-product")]
    public void UndeclaredShortcutProductCannotPlanOrProjectLinks(string id)
    {
        var location = Location(id);
        Assert.ThrowsExactly<NotSupportedException>(() => DeploymentShortcuts.Plan(location, @"D:\TestMenu", @"D:\TestDesktop", @"D:\TestStartup"));
        Assert.ThrowsExactly<NotSupportedException>(() => DeploymentShortcuts.Create(location, @"D:\TestMenu", @"D:\TestDesktop"));
        Assert.ThrowsExactly<NotSupportedException>(() => DeploymentShortcuts.Remove(location, @"D:\TestMenu", @"D:\TestDesktop"));
        Assert.IsFalse(DeploymentShortcuts.ReadAutoStart(location, @"D:\TestStartup"));
    }

    [TestMethod]
    [DataRow("unknown-product")]
    public void UnentitledProductCannotOpenStandaloneOperations(string id)
    {
        // Reject the supplied product identity before opening a deployment or inventory path.
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => OperationsInstallation.Load("", id));
    }

    static DeploymentLocation Location(string id) => new(id, new string('a', 40), @"D:\Releases\build-12345678",
        @"D:\Config", @"D:\Data", "S-1-5-21-100-200-300-1001", Shortcuts: new(true, true, true));
}
