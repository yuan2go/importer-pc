using System.Runtime.InteropServices;
using Ipc.Platform;

namespace Ipc.Drivers.Hikrobot.Mvs;

// One real implementation for independently signed use and the current built-in SM composition.
public static class BundledMvs
{
    static T Resource<T>(string name)
    {
        using var stream = typeof(BundledMvs).Assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException("MVS resource missing: " + name);
        using var reader = new StreamReader(stream);
        return Wire.Decode<T>(reader.ReadToEnd());
    }
    public const string ReaderImplementation = "hikrobot-mvs-reader";
    public const string ReaderContract = "HIKROBOT-MVS-READRESULT-v1";
    public static CapabilityDescriptor ReaderDescriptor { get; } = new("observation", ReaderImplementation, "1.0.0", ReaderContract, Resource<ParameterField[]>("Mvs.ReaderParameters.json"), new());
    static readonly object resolverGate = new();
    static bool resolverSet;
    public static IControlledObservationSource CreateReader(DeviceBinding binding)
    {
        var parameters = binding.Parameters ?? [];
        ReaderSettings.ValidateEngine(parameters.GetValueOrDefault("reader.engine"));
        EnsureNativeResolver();
        // The lifecycle worker is responsible for loading the native library.
        return new MvsAcquisition(new(binding.DeviceId, binding.DeviceId, parameters),
            new MvidApi(parameters.GetValueOrDefault("code.encoding", "utf-8")));
    }

    public static void ValidateReaderParameters(IReadOnlyDictionary<string, string> parameters)
    {
        ReaderSettings.ValidateEngine(parameters.GetValueOrDefault("reader.engine"));
        var supported = parameters.Where(pair => pair.Key is not ("code.formats" or "code.try-invert") &&
            (pair.Key != "reader.engine" || !string.IsNullOrEmpty(pair.Value))).ToDictionary();
        var issues = ExtensionSchema.Validate(ReaderDescriptor.Parameters, supported);
        if (issues.Length != 0) throw new InvalidDataException(string.Join("; ", issues));
    }

    public static bool SupportsReaderEngine(string? readerEngine) => ReaderSettings.SupportsEngine(readerEngine);

    static void EnsureNativeResolver()
    {
        lock (resolverGate)
        {
            if (!resolverSet)
            {
                NativeLibrary.SetDllImportResolver(typeof(BundledMvs).Assembly, (name, _, _) =>
                    name == MvidNative.Library ? MvidRuntime.Load() :
                    0);
                resolverSet = true;
            }
        }
    }
    internal static IMvsApi CreateIdentityApi(string _)
    {
        EnsureNativeResolver();
        return new MvidApi("utf-8");
    }
}
