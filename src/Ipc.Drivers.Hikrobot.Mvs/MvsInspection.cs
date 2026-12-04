using Ipc.Platform;
namespace Ipc.Drivers.Hikrobot.Mvs;

internal sealed partial class MvsAcquisition : IObservationInspectionSource
{
    readonly object inspectionGate = new();
    InspectionRegistration? inspection;
    string? inspectionFailure;
    TaskCompletionSource? cacheCutover;
    InspectionRegistration? afterCacheCutover;
    public string? InspectionFailure => Volatile.Read(ref inspectionFailure);
    public async Task SetInspectionAsync(InspectionRegistration? registration, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposeRequested, this);
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Task barrier;
            var applyWithoutWorker = false;
            lock (inspectionGate)
            {
                cacheCutover ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                afterCacheCutover = registration;
                // Retain isolation until the capture worker drains the native queue.
                var transient = inspection?.Isolated == true ? inspection : registration;
                inspection = transient is null ? null : transient with { CaptureImages = false, DecodeAllowed = _ => false };
                barrier = cacheCutover.Task;
                applyWithoutWorker = worker is null || worker.IsCompleted;
            }
            if (applyWithoutWorker)
            {
                try { await Task.Run(ApplyInspectionCacheCutover, CancellationToken.None).ConfigureAwait(false); }
                catch { await barrier.ConfigureAwait(false); throw; }
            }
            else if (worker is { } capture)
            {
                // A pending cache boundary has no executor once Capture exits. Observe
                // the actual task as well as the barrier, including the race where it
                // exits just after the IsCompleted check above. Keep isolation on failure.
                var completed = await Task.WhenAny(barrier, capture).WaitAsync(token).ConfigureAwait(false);
                if (completed == capture && !barrier.IsCompleted) RejectInspectionAfterCaptureExit(barrier);
            }
            // Cancellation only cancels waiting; it never claims that a native call drained.
            await barrier.WaitAsync(token).ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }
    void RejectInspectionAfterCaptureExit(Task barrier)
    {
        var error = new IOException("MVS acquisition ended before inspection cutover; isolation retained: " + Failure);
        lock (inspectionGate)
        {
            if (barrier.IsCompleted) return;
            inspectionFailure = error.Message;
            if (cacheCutover?.Task == barrier)
            {
                var completion = cacheCutover; cacheCutover = null; afterCacheCutover = null;
                completion.TrySetException(error);
            }
        }
    }
    void ApplyInspectionCacheCutover()
    {
        TaskCompletionSource? completion;
        lock (inspectionGate) completion = cacheCutover;
        if (completion is null) return;
        try
        {
            if (grabbing) { PhaseTo("inspection-sdk-buffer-cutover"); api.ClearBuffers(); }
            lock (inspectionGate)
            {
                if (pendingArrival is { } arrival)
                {
                    productionArrival = arrival; pendingArrival = null;
                    stillness.Reset(); trayPresence.BreakContinuity();
                }
                inspection = afterCacheCutover; afterCacheCutover = null; cacheCutover = null; inspectionFailure = null;
            }
            completion.TrySetResult();
        }
        catch (Exception error)
        {
            var production = pendingArrival is not null;
            lock (inspectionGate) { pendingArrival = null; cacheCutover = null; afterCacheCutover = null; inspectionFailure = "SDK缓存切换未完成；保留隔离：" + error.GetType().Name; }
            completion.TrySetException(error);
            if (!production) throw;
        }
    }
    InspectionRegistration? CurrentInspection()
    {
        lock (inspectionGate) return inspection;
    }
    void PublishInspection(InspectionRegistration registration, InspectedFrame frame)
    {
        try
        {
            if (registration.Receive(frame)) return;
            Volatile.Write(ref inspectionFailure, "关联图像采集未接收；会话存在证据缺口，隔离状态不自动解除。");
        }
        catch (Exception error) { Volatile.Write(ref inspectionFailure, "关联证据采集失败：" + error.GetType().Name); }
        lock (inspectionGate)
        {
            // Preserve suppression identity after collection failure. Never silently
            // convert the same isolated frame to a business observation.
            if (inspection?.Id == registration.Id) inspection = registration with { Receive = _ => false, CaptureImages = false };
            if (afterCacheCutover?.Id == registration.Id) afterCacheCutover = afterCacheCutover with { Receive = _ => false, CaptureImages = false };
        }
    }
}
