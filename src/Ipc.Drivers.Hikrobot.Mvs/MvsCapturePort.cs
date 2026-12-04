using Ipc.Platform;

namespace Ipc.Drivers.Hikrobot.Mvs;

internal sealed record MvsDevice(string Ip, string Serial, string Model, string Firmware, byte[] Descriptor);
internal sealed record MvsFrame(nint Data, uint Width, uint Height, uint PixelType, ulong Length, uint Number, uint Trigger, uint LostPackets, uint ExtraType = 0, uint SubImages = 0,
    ulong DeviceTimestampRaw = 0, long HostTimestampRaw = 0)
{
    internal RecognitionSymbol[]? NativeSymbols { get; init; }
    internal MvsFrameRejection? NativeRejection { get; init; }
    internal double NativeRecognitionMs { get; init; }
}
internal interface IMvsApi
{
    void Initialize();
    MvsDevice[] Enumerate();
    void Create(MvsDevice device);
    void Open();
    uint EnumValue(string key);
    float? TryFloatValue(string key) => null;
    void SetEnumValue(string key, uint value) => throw new NotSupportedException("This port cannot configure continuous acquisition");
    long PayloadSize();
    void ConfigureBuffers(uint nodes, uint strategy = 0);
    void Start();
    MvsFrame? Acquire();
    MvsFrame? AcquirePreview() => Acquire();
    bool HasFrame { get; }
    void Release();
    void ClearBuffers() => throw new NotSupportedException("The port cannot certify an SDK buffer cutover");
    bool Connected();
    void Stop();
    void Close();
    void Destroy();
    void Shutdown();
}
