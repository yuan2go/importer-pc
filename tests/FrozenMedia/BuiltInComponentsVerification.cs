using System.Security.Principal;
using Ipc.Application.Contracts;
using Ipc.Assembly;
using Ipc.Platform;

if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
var media = DeploymentMedia.Inspect(args[0], "sportmaster");
var configuration = Wire.Decode<ParcelConfiguration>(File.ReadAllText(args[1]));
await using var registry = ParcelAssembly.CreateCapabilityRegistry();
var policy = ParcelAssembly.CreateCapabilityPolicy();
var catalog = registry.Catalog(policy);
var readers = configuration.Topology!.Readers;
Check(readers.Length > 0 && readers.All(binding =>
    registry.RequireReader(binding.Driver) is { IsAvailableInProduction: true, IsSimulationOnly: false } reader &&
    catalog.Contains(reader.Descriptor)), "production camera driver comes from the built-in module");
var integration = registry.RequireBinding(configuration.Wcs!);
Check(integration is IBuiltInIntegrationProvider { IsSimulation: false } && catalog.Contains(integration.Descriptor),
    "configured RCS implementation and exact contract come from the built-in module");

var module = new SportmasterRcsComponentModule();
try
{
    await using var duplicate = BuiltInCapabilityRegistry.FromModules([module, module]);
    throw new InvalidOperationException("Duplicate module was accepted.");
}
catch (ArgumentException error) when (error.Message.Contains("duplicate capability module ID", StringComparison.Ordinal))
{
    Check(true, "duplicate module registration is rejected");
}

var root = Directory.CreateDirectory(args[2]).FullName;
var seed = Directory.CreateDirectory(Path.Combine(root, "seed")).FullName;
File.Copy(args[1], Path.Combine(seed, "business.json"));
using var identity = WindowsIdentity.GetCurrent();
RejectExternal(Path.Combine(root, "external-trust.json"), [], "external trust file input is refused");
RejectExternal(null, [Path.Combine(root, "external-component.zip")], "external component path is refused");

void RejectExternal(string? trust, string[] packages, string detail)
{
    try
    {
        _ = ParcelStartupServices.Review(media, identity.User!.Value, Path.Combine(root, "absent-data"), seed, trust, packages, false);
        throw new InvalidOperationException("External deployment input was accepted.");
    }
    catch (InvalidDataException error) when (error.Message.Contains("已移除外部动态插件加载", StringComparison.Ordinal))
    {
        Check(!Directory.Exists(Path.Combine(root, "absent-data")), detail);
    }
}

static void Check(bool ok, string detail)
{
    if (!ok) throw new InvalidOperationException(detail);
    Console.WriteLine("PASS BUILT-IN " + detail);
}
