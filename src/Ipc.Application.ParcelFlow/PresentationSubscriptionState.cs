using System.Threading.Channels;
using Ipc.Application.Contracts;
using Ipc.Platform;

namespace Ipc.Application.ParcelFlow;

internal sealed class PresentationSubscriptionState
{
    internal readonly object Sync = new();
    internal readonly Channel<byte> Changes = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, AllowSynchronousContinuations = false });

    // Caller must hold Sync for subscriber, reader and projection state.
    readonly HashSet<PresentationSubscription> subscribers = [];
    internal readonly Dictionary<string, DeviceState> ReaderStates = [];
    internal ParcelInputSnapshot[] SnapshotInputs = [];
    internal string? SnapshotJson, Failure;
    internal long SnapshotTicks;
    long version;
    internal Task? Publisher;

    internal int SubscriberCount => subscribers.Count;

    internal IParcelPresentationSubscription AddSubscriber(Guid runtimeId)
    {
        if (subscribers.Count >= 8) throw new InvalidOperationException("Presentation subscriber budget exhausted");
        var subscriber = new PresentationSubscription(this, runtimeId);
        subscribers.Add(subscriber);
        return subscriber;
    }

    internal void Offer(ParcelReadFeedback[] reads, DeviceState[] devices, ParcelCameraReadFeedback[] camera)
    {
        foreach (var subscriber in subscribers)
            subscriber.Offer(++version, SnapshotJson, SnapshotTicks, reads, devices, Failure, camera);
    }

    internal void CloseSubscribers()
    {
        lock (Sync)
            foreach (var subscriber in subscribers.ToArray()) subscriber.Dispose();
    }

    sealed class PresentationSubscription(PresentationSubscriptionState owner, Guid runtimeId) : IParcelPresentationSubscription
    {
        readonly object sync = new();
        readonly Channel<byte> ready = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, AllowSynchronousContinuations = false });
        bool closed;
        int reading;
        long version, ticks, deliveredTicks;
        string? encoded, failure;
        ParcelReadFeedback[] reads = [];
        DeviceState[] readers = [];
        ParcelCameraReadFeedback[] cameraReads = [];
        public void Offer(long next, string? snapshot, long published, ParcelReadFeedback[] feedback, DeviceState[] devices, string? error, ParcelCameraReadFeedback[] camera)
        {
            lock (sync)
            {
                if (closed) return;
                version = next; encoded = snapshot; ticks = published; reads = feedback; readers = devices; failure = error;
                cameraReads = camera;
                ready.Writer.TryWrite(0);
            }
        }
        public async ValueTask<ParcelPresentationUpdate> ReadAsync(CancellationToken token)
        {
            BeginRead();
            try
            {
                await ready.Reader.ReadAsync(token).ConfigureAwait(false);
                string? json, error; long id, published; ParcelReadFeedback[] feedback; DeviceState[] devices; ParcelCameraReadFeedback[] camera;
                lock (sync)
                {
                    json = TakeSnapshotJson();
                    error = failure; id = version; published = ticks;
                    feedback = (ParcelReadFeedback[])reads.Clone(); devices = (DeviceState[])readers.Clone();
                    camera = cameraReads.Select(c => c with { Frame = c.Frame with { Codes = c.Frame.Codes?.ToArray(), Formats = c.Frame.Formats?.ToArray() } }).ToArray();
                }
                // Each subscriber receives a detached mutable-array graph. The only shared
                // business projection is an immutable string; deserialization never holds a gate.
                var snapshot = json is null ? null : Wire.Decode<ParcelSnapshot>(json) with { PublishedTicks = published };
                return new(runtimeId, id, snapshot, feedback, devices, error) { CameraReads = camera };
            }
            finally { Volatile.Write(ref reading, 0); }
        }
        public async ValueTask<ParcelSnapshotPublication> ReadSnapshotAsync(CancellationToken token)
        {
            BeginRead();
            try
            {
                await ready.Reader.ReadAsync(token).ConfigureAwait(false);
                lock (sync) return new(runtimeId, ticks, TakeSnapshotJson(), null, failure);
            }
            finally { Volatile.Write(ref reading, 0); }
        }

        void BeginRead()
        {
            if (Interlocked.CompareExchange(ref reading, 1, 0) != 0)
                throw new InvalidOperationException("Only one presentation read per subscriber may be in flight");
        }

        string? TakeSnapshotJson()
        {
            ObjectDisposedException.ThrowIf(closed, this);
            var json = ticks != deliveredTicks ? encoded : null;
            deliveredTicks = ticks;
            return json;
        }

        public void Dispose()
        {
            lock (owner.Sync)
            {
                lock (sync) { if (closed) return; closed = true; encoded = null; reads = []; readers = []; cameraReads = []; ready.Writer.TryComplete(); }
                owner.subscribers.Remove(this);
            }
        }
    }
}
