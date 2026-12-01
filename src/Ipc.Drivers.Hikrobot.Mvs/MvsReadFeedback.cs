using Ipc.Platform;

namespace Ipc.Drivers.Hikrobot.Mvs;

internal sealed partial class MvsAcquisition
    : IObservationReadFeedbackSource
{
    public event Action<ObservationReadFeedback>? ReadFeedback;
    void PublishReadFeedback(uint number, DateTimeOffset observedAt, long completedTicks, int count, bool rejected = false, long? scene = null, string? failureReason = null, string[]? formats = null, string[]? codes = null)
    {
        if (Recognizes)
            ReadFeedback?.Invoke(new(DeviceId, Epoch, number, FramePrefix + ".frame." + number, observedAt, completedTicks, count,
                rejected ? ObservationReadOutcome.RejectedFrame : count == 0 ? ObservationReadOutcome.NoCode : ObservationReadOutcome.Codes) { Scene = scene, FailureReason = failureReason, Formats = formats, Codes = codes });
    }
}
