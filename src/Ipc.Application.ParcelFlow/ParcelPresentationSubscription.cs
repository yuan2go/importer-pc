using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

public sealed partial class ParcelRuntime : IParcelPresentationSource
{
    readonly PresentationSubscriptionState presentationState = new();

    public IParcelPresentationSubscription SubscribePresentation()
    {
        lock (presentationState.Sync)
        {
            ObjectDisposedException.ThrowIf(disposed || stopping.IsCancellationRequested, this);
            var subscription = presentationState.AddSubscriber(runtimeId);
            OfferPresentation(); InvalidatePresentation();
            return subscription;
        }
    }
    void InvalidatePresentation() => presentationState.Changes.Writer.TryWrite(0);
    // Called only with the short presentation lock. Never calls a consumer, UI, DB or device.
    void OfferPresentation()
    {
        var reads = ProjectedReads(presentationState.SnapshotInputs); var devices = presentationState.ReaderStates.Values.ToArray();
        var camera = ProjectedCameraReads(reads);
        presentationState.Offer(reads, devices, camera);
    }
    void RecordPresentationHealth(DeviceHealthConfirmation value)
    {
        lock (presentationState.Sync)
        {
            presentationState.ReaderStates[value.DeviceId] = new(value.DeviceId, value.Epoch, 0, value.Health,
                value.ConfirmedAt, value.ConfirmedAt, value.ValidUntil, value.Source) { ResourceInUse = value.ResourceInUse };
            OfferPresentation();
        }
        InvalidatePresentation();
    }
    void StartPresentationPublisher() => presentationState.Publisher = Task.Run(async () =>
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                // Event-driven business updates; the one-second watchdog renews time-dependent
                // authority/health expiry, including cases with no business commits at all.
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                wake.CancelAfter(TimeSpan.FromSeconds(1));
                try { await presentationState.Changes.Reader.ReadAsync(wake.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!stopping.IsCancellationRequested) { }
                while (presentationState.Changes.Reader.TryRead(out _)) { }
                lock (presentationState.Sync) if (presentationState.SubscriberCount == 0) continue;
                try
                {
                    var snapshot = await BuildSnapshotAsync(stopping.Token).ConfigureAwait(false);
                    stopping.Token.ThrowIfCancellationRequested();
                    lock (presentationState.Sync)
                    {
                        presentationState.SnapshotJson = snapshot.EncodedJson; presentationState.SnapshotTicks = snapshot.PublishedTicks;
                        presentationState.SnapshotInputs = snapshot.Inputs;
                        presentationState.Failure = fatalStorage.Task.IsCompleted ? Volatile.Read(ref failure) : null;
                        OfferPresentation();
                    }
                }
                catch (Exception error) when (!stopping.IsCancellationRequested)
                {
                    lock (presentationState.Sync) { presentationState.Failure = "Presentation snapshot unavailable: " + error.GetType().Name; OfferPresentation(); }
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            presentationState.CloseSubscribers();
        }
    });
}
