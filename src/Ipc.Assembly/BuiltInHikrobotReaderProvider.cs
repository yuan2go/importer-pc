using Ipc.Application.Contracts;
using Ipc.Drivers.Hikrobot.Mvs;
using Ipc.Platform;

namespace Ipc.Assembly;

internal sealed class BuiltInHikrobotReaderProvider(CameraIdentityLookup? lookup = null) : IBuiltInReaderProvider
{
    public string DriverId => BundledMvs.ReaderImplementation;
    public bool IsSimulationOnly => false;
    public bool SupportsLiveReload => true;
    public bool IsAvailableInProduction => true;
    public CapabilityDescriptor Descriptor => BundledMvs.ReaderDescriptor;
    public ICameraDiscoveryProvider Discovery { get; } = new DiscoveryProvider(lookup ?? new());

    public void ValidateBinding(ParcelConfiguration config, DeviceBinding binding)
    {
        try { BundledMvs.ValidateReaderParameters(binding.Parameters ?? []); }
        catch (InvalidDataException error)
        { throw new InvalidDataException("驱动/" + binding.DeviceId + ": " + error.Message, error); }
    }

    public void ValidateGroup(ParcelConfiguration config, IReadOnlyList<DeviceBinding> activeBindings) => HikrobotReaderBindings.Validate(config);
    public IControlledObservationSource Create(DeviceBinding binding) => BundledMvs.CreateReader(binding);

    sealed class DiscoveryProvider(CameraIdentityLookup lookup) : ICameraDiscoveryProvider
    {
        public string DriverId => BundledMvs.ReaderImplementation;
        public bool SupportsEngine(string readerEngine) => BundledMvs.SupportsReaderEngine(readerEngine);
        public DiscoveredCamera[] Discover(string readerEngine) => lookup.Discover(readerEngine)
            .Select(d => new DiscoveredCamera(d.Ip, d.Serial, d.Model, d.Firmware, d.HasIpConflict)).ToArray();
        public string ReadSerial(string ip, string readerEngine) => lookup.Read(ip, readerEngine);
        public ValueTask DisposeAsync() => lookup.DisposeAsync();
    }
}

public sealed class HikrobotMvsDriverModule : ICapabilityModule
{
    public string ModuleId => "hikrobot-mvs";
    public IEnumerable<IBuiltInProvider> CreateProviders() => [new BuiltInHikrobotReaderProvider()];
}
