using Ipc.Application.Contracts;
using Ipc.Application.ParcelFlow;

static class MonitorDrainFixture
{
    static async Task Wait(ParcelRuntime app, Func<ParcelSnapshot, bool> done)
    {
        for (var i = 0; i < 250; i++) { if (done(await app.SnapshotAsync())) return; await Task.Delay(10); }
        throw new TimeoutException("LIA actual runtime did not reach expected fact");
    }
    internal static async Task<T> AfterMonitorDrain<T>(ParcelRuntime app, Func<Task<T>> action, params string[] expectedPorts)
    {
        // Reuse the real pre-reservation seam. Never relax the runtime fence or
        // retry a possibly accepted action to turn a busy outcome into success.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prior = app.BeforeMonitorProbe;
        app.BeforeMonitorProbe = (port, token) => { arrived.TryAdd(port, 0); entered.TrySetResult(); return release.Task.WaitAsync(token); };
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Wait(app, s => s.Availability!.Configure && expectedPorts.All(arrived.ContainsKey));
            return await action();
        }
        finally { app.BeforeMonitorProbe = prior; release.TrySetResult(); }
    }
}
