using Ipc.Drivers.Hikrobot.Mvs;

internal static class BundledNativeVerification
{
    public static Task Run()
    {
        var api = BundledMvs.CreateIdentityApi("mvid-native");
        try
        {
            api.Initialize();
            Console.WriteLine($"MVID SDK {MvidNative.Version}; enumerated {api.Enumerate().Length} camera(s).");
        }
        finally { api.Shutdown(); }
        return Task.CompletedTask;
    }
}
