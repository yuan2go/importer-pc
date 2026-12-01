using Ipc.Application.Contracts;
using Ipc.Platform;
namespace Ipc.Assembly;

public static class ParcelAssembly
{
    public static Ipc.Application.ParcelFlow.FlowDefinition Definition() =>
        new Ipc.Application.Sportmaster.SportmasterFlow();

    public static ProductCapabilityPolicy CreateCapabilityPolicy() => CreateCapabilityPolicy(Definition().Id);

    public static ProductCapabilityPolicy CreateCapabilityPolicy(string applicationId)
    {
        if (!string.Equals(applicationId, Definition().Id, StringComparison.Ordinal))
            throw new ArgumentException("Capability policy belongs to another Application", nameof(applicationId));
        return new(applicationId, builtInOnly: true, supportsExternalExtensions: false, supportsLiveReload: true,
            allowedSimulationReaderDrivers: ["manual", "tcp-line"], excludedReferenceCatalogProviders: ["tcp-line"])
        {
#if CAPABILITY_VERIFICATION
            AllowsMixedVerificationProducts = true
#endif
        };
    }

    public static BuiltInCapabilityRegistry CreateCapabilityRegistry()
    {
        var providers = BuiltInReferenceProviders.Create(b => new Ipc.Integrations.ReferenceWcs(b, BuiltInReferenceProviders.PeerDirectory(b))).ToList();
#if INCLUDE_HIKROBOT_MVS
        providers.Add(new BuiltInHikrobotReaderProvider());
#endif
#if INCLUDE_SPORTMASTER_RCS
        providers.Add(new BuiltInSportmasterRcsProvider());
#endif
#if INCLUDE_HIKROBOT_MVS
        return new(providers);
#else
        return new(providers, HikrobotReaderBindings.Validate);
#endif
    }

#if !CAPABILITY_VERIFICATION
    public static IBusinessRuntime Create(BusinessLaunch launch)
    {
        ParcelRuntimeSetup.Prepare();
        MachineRuntimePolicy.RequireRuntimeIdentity();
        ParcelCapabilityFactory.RegisterContracts();
        var businessAssembly = Definition().GetType().Assembly;
        var compatibility = BusinessCompatibility.Read(businessAssembly);
        var factory = new ParcelCapabilityFactory(launch, compatibility, businessAssembly);
        var runtime = Ipc.Application.Sportmaster.SportmasterApplication.Create(launch, factory);
        runtime.ManagementPasswordSetupApproval = password => ParcelStartupServices.ManagementMode(launch).ConfigureManagementPasswordAsync(password);
        if (ProductDeploymentCatalog.Require(runtime.Id).UsesStrictWindowsStorage)
        {
            var deployment = DeploymentMedia.ReadInstalled(AppContext.BaseDirectory, runtime.Id);
            runtime.AcquireRootOwnership = () => ApplicationRootOwnership.AcquireRuntime(runtime.Id, launch.DataRoot, () =>
            {
                if (deployment is not null) DeploymentMedia.RequireRuntimeLocation(deployment,
                    DeploymentMedia.ReadInstalled(AppContext.BaseDirectory, runtime.Id), launch.DataRoot, launch.ConfigurationDirectory);
            });
        }
        runtime.ManagementPasswordResetApproval = password => ParcelStartupServices.ManagementMode(launch).ResetManagementPasswordAsync(password);
        runtime.ManagementPasswordRecoveryInspection = () => ParcelStartupServices.ManagementMode(launch).InspectManagementPasswordRecoveryAsync();
        ApplicationReleaseValidation.ValidateIfPublished(AppContext.BaseDirectory, runtime.Id, runtime.Presentation, businessAssembly);
        return runtime;
    }
#endif
}
#if !CAPABILITY_VERIFICATION
static class InstalledBusiness
{
    public static BusinessAssembly Create() => new(
        "sportmaster",
        ParcelAssembly.Create);
}
#endif
