using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;
using Ipc.Platform;
namespace Ipc.Assembly;

public sealed class ParcelCapabilityFactory : IParcelCapabilityFactory
{
    readonly BusinessLaunch launch;
    readonly BusinessCompatibility? compatibility;
    readonly BuiltInCapabilityRegistry registry;
    readonly ProductCapabilityPolicy policy;

    public ParcelCapabilityFactory(BusinessLaunch launch, BusinessCompatibility? compatibility = null)
        : this(launch, ParcelAssembly.CreateCapabilityRegistry(), ParcelAssembly.CreateCapabilityPolicy(), compatibility)
    { }

    public ParcelCapabilityFactory(BusinessLaunch launch, BuiltInCapabilityRegistry registry, ProductCapabilityPolicy policy,
        BusinessCompatibility? compatibility = null)
    {
        this.launch = launch;
        this.registry = registry;
        this.policy = policy;
        this.compatibility = compatibility;
    }

    ResourceLease? devices;
    readonly List<IAsyncDisposable> constructed = [];
    readonly List<IAsyncDisposable> failedLiveCleanup = [];
    internal Action<string>? Boundary { get; set; }
    internal Action<string> RequireProductionManagement { get; init; } = LocalManagementMode.RequireProduction;
    internal Func<string?, string> ResolveDeviceLeaseRoot { get; init; } = MachineRuntimePolicy.ResolveLeaseRoot;
    bool transferred;
    public DiscoveredCamera[] DiscoverCameras(string readerEngine) =>
        registry.FindCameraDiscovery(readerEngine).Discover(readerEngine);

    public string ReadCameraSerial(string ip, string readerEngine) =>
        registry.FindCameraDiscovery(readerEngine).ReadSerial(ip, readerEngine);

    void RequireProduct(ParcelConfiguration c)
    {
        if (c.ApplicationId != policy.ApplicationId)
            throw new InvalidDataException("Capability policy belongs to another Application");
    }

    public string? AdmissionFailure(ParcelConfiguration config) => config.ApplicationId == policy.ApplicationId
        ? null : "Capability policy belongs to another Application";

    // Read-only semantics also apply to historical bindings of the same implementation.
    // Construction and configuration admission still require the exact current tuple.
    IBuiltInBindingProvider BindingMetadata(CapabilityBinding b) =>
        registry.FindBinding(b.Implementation) is { } provider && provider.Descriptor.Kind == b.Kind ? provider :
            throw new InvalidDataException("No approved capability implementation: " + b.Implementation);

    public bool SimulationIdentity(CapabilityBinding binding)
    {
        ParcelBindings.RequireRegisteredBinding(binding);
        return BindingMetadata(binding).IsSimulation;
    }

    public bool MatchesOriginalResponse(FrozenRequest request, StageReply reply) =>
        BindingMetadata(request.Binding) is IBuiltInIntegrationProvider provider && provider.MatchesOriginalResponse(request, reply);

    public ParcelConfiguration Normalize(ParcelConfiguration configuration)
    {
        RequireProduct(configuration);
        ParcelBindings.RequireRegisteredConfiguration(configuration);
        CapabilityBinding? Resolve(CapabilityBinding? binding)
        {
            if (binding is null) return null;
            // Protocol defaults also normalize an old candidate before exact
            // provider admission. Frozen requests never enter this path.
            if (registry.FindIntegrationForProtocol(binding) is { } integration)
                binding = integration.NormalizeProtocol(configuration, binding);
            return registry.FindBinding(binding.Implementation) is { } provider && provider.Contract == binding.Contract ?
                provider.Normalize(launch, configuration, binding) : binding;
        }
        return configuration with { CapabilityInstances = configuration.CapabilityInstances?.Select(x => Resolve(x)!).ToArray(), Wcs = Resolve(configuration.Wcs), Plc = Resolve(configuration.Plc), Images = configuration.Images is { } i ? i with { Uploader = Resolve(i.Uploader)! } : null };
    }

    bool ReaderAllowed(ParcelConfiguration c, IBuiltInReaderProvider provider) =>
        provider.IsAvailableInProduction || c.Mode == RunMode.Simulation && policy.AllowedSimulationReaderDrivers.Contains(provider.DriverId);

    public void Validate(ParcelConfiguration config) => Validate(config, requireManagement: true);
    public void ValidateStructure(ParcelConfiguration config) => Validate(config, requireManagement: false);

    void Validate(ParcelConfiguration c, bool requireManagement)
    {
        RequireProduct(c);
        ParcelBindings.RequireRegisteredConfiguration(c);
        var readers = ParcelBindings.Readers(c);
        foreach (var reader in readers)
            if (registry.FindReader(reader.Driver) is not { } provider || !ReaderAllowed(c, provider))
                throw new InvalidDataException("当前装配不支持此相机驱动，请选择已安装的内置驱动。原配置已保留。");
        var setupErrors = ParcelConnectionSetup.Validate(c, ProductDeploymentCatalog.Find(policy.ApplicationId)?.SupportsDeferredConnections == true);
        if (setupErrors.Length != 0) throw new InvalidDataException(string.Join("; ", setupErrors));
        var inventoryErrors = ParcelConfigurationRules.ValidateCapabilityInventory(c);
        if (inventoryErrors.Length != 0) throw new InvalidDataException(string.Join("; ", inventoryErrors));
        if (requireManagement && c.Mode == RunMode.Production) RequireProductionManagement(launch.DataRoot);
        if (requireManagement && c.Mode == RunMode.Production && readers.Any(r => registry.RequireReader(r.Driver).IsSimulationOnly))
            throw new InvalidDataException("Production NotReady: a real reader is required");
        // Preflight the selected protocol first for precise diagnostics. Provider
        // admission and construction still require the exact registered binding.
        if (c.Wcs is { } selected && !ParcelConnectionSetup.IsDeferred(c, selected.InstanceId))
            registry.FindIntegrationForProtocol(selected)?.ValidateSelectedProtocol(c, selected);
        var bound = ParcelBindings.Bound(c).ToArray();
        var bindings = bound.Concat((c.CapabilityInstances ?? [])).DistinctBy(x => x.InstanceId).ToArray();
        if (compatibility is not null)
        {
            if (compatibility.ApplicationId != c.ApplicationId) throw new InvalidDataException("Business compatibility belongs to another Application");
            _ = compatibility.Require(SelectedProviders(c));
        }
        var activeReaders = readers.Where(r => !ParcelConnectionSetup.IsDeferred(c, r.DeviceId)).ToArray();
        foreach (var reader in readers)
        {
            var provider = registry.RequireReader(reader.Driver);
            if (!ParcelConnectionSetup.IsDeferred(c, reader.DeviceId)) provider.ValidateBinding(c, reader);
        }
        registry.ValidateReaderGroups(c, activeReaders);
        foreach (var camera in bound.Where(b => b.Kind == "camera"))
        {
            var position = ParcelBindings.Positions(c).SingleOrDefault(p => ParcelBindings.Camera(c, p.Id)?.InstanceId == camera.InstanceId);
            var sharedReader = ParcelBindings.Readers(c).SingleOrDefault(r => r.DeviceId == camera.Target);
            if (sharedReader is null) continue;
            if (position?.ReaderDeviceId != sharedReader.DeviceId) throw new InvalidDataException("Capture cannot borrow another position's physical reader");
            if (registry.FindReader(sharedReader.Driver)?.SupportsSharedImageCapture == false) throw new InvalidDataException("TCP条码连接不提供图像采集能力");
        }
        var deviceCapabilities = bound.Where(b => b.Kind is "weight" or "plc" or "camera").ToArray();
        if (deviceCapabilities.GroupBy(b => b.Target).Any(g => g.Count() > 1) || deviceCapabilities.Any(b => b.Kind != "camera" && ParcelBindings.Readers(c).Any(r => r.DeviceId == b.Target)))
            throw new InvalidDataException("Physical device cannot be occupied by incompatible capability roles");
        if (bound.Any(x => !x.Enabled)) throw new InvalidDataException("A bound provider must be enabled");
        foreach (var binding in bindings)
        {
            var provider = registry.RequireBinding(binding);
            if (ParcelConnectionSetup.IsDeferred(c, binding.InstanceId))
            {
                if (provider is not IBuiltInIntegrationProvider integration)
                    throw new InvalidDataException("延后配置的RCS仍须使用当前已支持的精确实现和合同。");
                integration.ValidateDeferred(binding);
            }
            else
            {
                provider.Validate(c, binding, requireManagement && provider.IsSimulation);
                if (bound.Any(x => x.InstanceId == binding.InstanceId))
                    ValidateRequirements(c, provider.Requirements, binding.Kind);
            }
        }
    }

    public ProviderVersion[] SelectedProviders(ParcelConfiguration c)
    {
        ParcelBindings.RequireRegisteredConfiguration(c);
        var selected = ParcelBindings.All(c).Where(b => b.Enabled).Select(b => new ProviderVersion(b.Kind, b.Implementation, b.Version, b.Contract)).ToList();
        foreach (var reader in ParcelBindings.Readers(c))
        {
            var descriptor = registry.RequireReader(reader.Driver).Descriptor
                ?? throw new InvalidDataException("Missing selected reader declaration: " + reader.Driver);
            selected.Add(new(descriptor.Kind, descriptor.Implementation, descriptor.Version, descriptor.Contract));
        }
        return selected.Distinct().ToArray();
    }
    internal static void ValidateRequirements(ParcelConfiguration c, CapabilityRequirements requirements, string kind)
    {
        if (kind is "integration" or "plc" or "camera" or "upload" && !requirements.BusinessAcceptance)
            throw new InvalidDataException("Application delivery requires authoritative business acceptance for " + kind);
        if (kind == "plc" && (!requirements.PhysicalConfirmation || !requirements.Query && !requirements.CompletesOnSubmit))
            throw new InvalidDataException("Application delivery requires physical completion on submit or authoritative original query");
        if (kind is "login" or "weight" or "camera" && (requirements.MeasuredWeight || requirements.ImageAddress) || kind == "upload" && requirements.ImageAddress)
            throw new InvalidDataException("Declared inputs create an impossible pre-capture/authentication or self-upload dependency");
        if (requirements.MeasuredWeight && c.Weight.Source != WeightSource.Measured)
            throw new InvalidDataException("Selected protocol requires an actual same-parcel measurement");
        if (requirements.ImageAddress && (c.Images?.Uploader is null || c.Images.Strategy != UploadStrategy.BeforeMain))
            throw new InvalidDataException("Selected protocol requires a confirmed image address before main flow");
    }
    public CapabilityRequirements Requirements(CapabilityBinding binding)
    {
        ParcelBindings.RequireRegisteredBinding(binding);
        return BindingMetadata(binding).Requirements;
    }

    public CapabilityCatalog Catalog() => new(registry.Catalog(policy), [], []);

    public ParcelPorts Create(ParcelConfiguration c)
    {
        Validate(c);
        var deviceIds = ParcelBindings.Readers(c).Where(r => !ParcelConnectionSetup.IsDeferred(c, r.DeviceId)).SelectMany(x => new[] { "device:" + x.DeviceId, "reader:" + x.DeviceId })
            .Concat(ParcelBindings.Bound(c).Where(x => x.Kind is "weight" or "plc" or "camera").SelectMany(x => new[] { "device:" + x.Target, x.Kind + ":" + x.Target })).Distinct();
        deviceIds = deviceIds.Concat(ParcelBindings.Readers(c).Where(r => !ParcelConnectionSetup.IsDeferred(c, r.DeviceId))
            .SelectMany(r => registry.FindReader(r.Driver)?.ResourceLeaseKeys(r) ?? []));
        var resources = deviceIds.ToArray();
        if (resources.Length > 0)
        {
            var resourceRoot = ResolveDeviceLeaseRoot(OperatingSystem.IsWindows() ? null : Path.Combine(launch.DataRoot, "Simulation", "resource-leases"));
            devices = new(resourceRoot, resources);
        }
        Dictionary<string, IControlledObservationSource> readers = [];
        foreach (var binding in ParcelBindings.Readers(c))
        {
            var source = ParcelConnectionSetup.IsDeferred(c, binding.DeviceId)
                ? new DeferredObservationSource(binding.DeviceId)
                : registry.RequireReader(binding.Driver).Create(binding);
            constructed.Add(source); Boundary?.Invoke("ReaderConstructed:" + binding.DeviceId);
            if (source.DeviceId != binding.DeviceId) throw new InvalidDataException("Reader returned the wrong stable identity");
            readers.Add(binding.DeviceId, source);
        }
        var reader = readers[c.Reader.DeviceId];
        Dictionary<string, string> hashes = [];
        T Own<T>(CapabilityBinding b, ICapabilityPort value) where T : class, ICapabilityPort
        {
            constructed.Add(value);
            hashes.Add(b.InstanceId, BuiltInFingerprint(value.GetType()));
            if (value.InstanceId != b.InstanceId || value is not T typed)
                throw new InvalidDataException("Capability returned a mismatched type or identity");
            return typed;
        }
        ICapabilityPort CreateDevice(CapabilityBinding binding, string? dataDirectory = null) =>
            registry.RequireBinding(binding) is IBuiltInDeviceProvider device ? device.Create(binding, dataDirectory) :
                throw new InvalidDataException("No registered device constructor for " + binding.Implementation);

        Dictionary<string, ICapabilityPort> devicePorts = [];
        foreach (var scaleBinding in ParcelBindings.Bound(c).Where(b => b.Kind == "weight"))
            devicePorts.Add(scaleBinding.InstanceId, Own<IControlledWeightSource>(scaleBinding, CreateDevice(scaleBinding)));
        var weight = c.Scale is null ? null : (IControlledWeightSource)devicePorts[c.Scale.InstanceId];
        var wcs = c.Wcs is { } w ? Own<IWcsPort>(w,
            ParcelConnectionSetup.IsDeferred(c, w.InstanceId) ? new DeferredWcsPort(w.InstanceId) :
                registry.RequireBinding(w) is IBuiltInIntegrationProvider provider ? provider.Create(c, w) :
                throw new InvalidDataException("No registered WCS constructor for " + w.Implementation)) : null;
        if (wcs is IWcsRuntimeConfiguration configuredWcs) configuredWcs.ConfigureRuntime(c);
        var plc = c.Plc is { } p ? Own<IPlcPort>(p, CreateDevice(p)) : null;
        var login = c.Login is { } a ? Own<IOperatorAuthenticator>(a, CreateDevice(a)) : null;
        foreach (var cameraBinding in ParcelBindings.Bound(c).Where(b => b.Kind == "camera"))
        {
            var path = Path.Combine(launch.DataRoot, c.Mode.ToString(), c.StationId, c.ApplicationId);
            var sameReader = readers.GetValueOrDefault(cameraBinding.Target);
            var imagePort = Own<IImageCamera>(cameraBinding,
                sameReader is not null ? BindReader(sameReader, cameraBinding, path) : CreateDevice(cameraBinding, path));
            devicePorts.Add(cameraBinding.InstanceId, imagePort);
        }
        var camera = c.Images is null ? null : (IImageCamera)devicePorts[c.Images.Camera.InstanceId];
        var uploader = c.Images?.Uploader is { } u ? Own<IImageUploader>(u, CreateDevice(u)) : null;
        // Software administration has its own credential store and never falls back to this port.
        transferred = true; return new(reader, weight, wcs, plc, hashes, login, camera, uploader, readers, devicePorts);
    }
    public ParcelLiveDevices? CreateLive(ParcelConfiguration c, IReadOnlyCollection<string> readerIds, bool integration)
    {
        if (!transferred || c.ApplicationId != policy.ApplicationId || !policy.SupportsLiveReload) return null;
        ParcelBindings.RequireRegisteredConfiguration(c);
        Dictionary<string, IControlledObservationSource> readers = [];
        Dictionary<string, string> hashes = [];
        IWcsPort? liveWcs = null;
        try
        {
            foreach (var id in readerIds)
            {
                var binding = ParcelBindings.Readers(c).SingleOrDefault(r => r.DeviceId == id);
                if (binding is null || ParcelConnectionSetup.IsDeferred(c, id) ||
                    registry.FindReader(binding.Driver) is not { SupportsLiveReload: true } provider ||
                    !ReaderAllowed(c, provider)) return Release();
                if (readers.ContainsKey(id)) throw new InvalidDataException("Duplicate live reader identity");
                var source = provider.Create(binding);
                readers.Add(id, source);
                if (source.DeviceId != id) throw new InvalidDataException("Reader returned the wrong stable identity");
            }
            if (integration)
            {
                if (c.Wcs is not { } w || ParcelConnectionSetup.IsDeferred(c, w.InstanceId) ||
                    registry.FindExactBinding(w) is not IBuiltInIntegrationProvider { SupportsLiveReload: true } provider) return Release();
                liveWcs = provider.Create(c, w);
                if (liveWcs.InstanceId != w.InstanceId) throw new InvalidDataException("Capability returned a mismatched identity");
                if (liveWcs is IWcsRuntimeConfiguration configuration) configuration.ConfigureRuntime(c);
                hashes.Add(w.InstanceId, BuiltInFingerprint(liveWcs.GetType()));
            }
            return new(readers, liveWcs, hashes);
        }
        catch (Exception original)
        {
            try { Release(); }
            catch (Exception cleanup) { throw new AggregateException("Live device construction and cleanup failed; factory retains failed owners", original, cleanup); }
            throw;
        }
        ParcelLiveDevices? Release()
        {
            List<Exception> failures = [];
            foreach (var resource in readers.Values.Cast<IAsyncDisposable>().Concat(liveWcs is null ? [] : new IAsyncDisposable[] { liveWcs }))
                try { resource.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                catch (Exception error) { failedLiveCleanup.Add(resource); failures.Add(error); }
            readers.Clear(); liveWcs = null;
            if (failures.Count != 0) throw new AggregateException("Live candidate cleanup failed; factory retains owners", failures);
            return null;
        }
    }
    static IImageCamera BindReader(IControlledObservationSource source, CapabilityBinding binding, string directory) => source is IReaderImageCapture provider
        ? provider.BindCapture(binding, directory) : throw new InvalidDataException("Reader does not expose controlled original-acquisition capture; a second connection is forbidden");
    static string BuiltInFingerprint(Type implementation)
    {
        Dictionary<string, string> closure = [];
        void Visit(System.Reflection.Assembly assembly)
        {
            var name = assembly.GetName().Name!;
            if (closure.ContainsKey(name)) return;
            closure.Add(name, Wire.FileHash(assembly.Location));
            foreach (var dependency in assembly.GetReferencedAssemblies().Where(x => x.Name!.StartsWith("Ipc.", StringComparison.Ordinal)))
                Visit(System.Reflection.Assembly.Load(dependency));
        }
        Visit(implementation.Assembly);
        return Wire.Hash(string.Join("\n", closure.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + ":" + x.Value)));
    }
    public async ValueTask DisposeAsync()
    {
        List<Exception> liveFailures = [];
        foreach (var resource in failedLiveCleanup.ToArray())
            try { await resource.DisposeAsync().ConfigureAwait(false); failedLiveCleanup.Remove(resource); }
            catch (Exception error) { liveFailures.Add(error); }
        if (liveFailures.Count != 0) throw new AggregateException("Live candidate release remains incomplete", liveFailures);
        // Discovery stays factory-owned after port transfer. Failed release keeps enclosing leases.
        await registry.DisposeAsync().ConfigureAwait(false);
        if (!transferred)
        {
            List<Exception> failures = [];
            foreach (var resource in constructed.ToArray().Reverse())
                try { await resource.DisposeAsync().ConfigureAwait(false); constructed.Remove(resource); } catch (Exception ex) { failures.Add(ex); }
            if (failures.Count != 0) throw new AggregateException("Partial construction cleanup failed; device leases retained", failures);
        }
        devices?.Dispose();
    }
}
