using System.Runtime.InteropServices;

namespace Ipc.Installer;

// The Windows Shell owns the window and runs its message pump on another thread.
// All dialog calls stay on the installer STA. The worker only publishes progress.
sealed class PreparationDialog : IProgress<PreparationProgress>, IDisposable
{
    readonly IProgressDialog dialog = (IProgressDialog)(object)new NativeProgressDialog();
    PreparationProgress? pending;
    string? lastStage;

    public string Prepare(InstallerPreparation preparation)
    {
        const uint noTimeNoMinimize = 0x0C;
        dialog.SetTitle(InstallerText.Get("Setup.Preparing"));
        dialog.SetCancelMsg(InstallerText.Get("Setup.CancelPreparing"), 0);
        dialog.StartProgressDialog(0, 0, noTimeNoMinimize, 0);
        using var cancellation = new CancellationTokenSource();
        using var operation = preparation.PrepareAsync(this, cancellation.Token);
        try
        {
            var completed = ((IAsyncResult)operation).AsyncWaitHandle;
            do
            {
                if (dialog.HasUserCancelled()) cancellation.Cancel();
                if (Interlocked.Exchange(ref pending, null) is { } progress && !cancellation.IsCancellationRequested)
                    Update(progress);
            } while (!completed.WaitOne(80));
        }
        catch
        {
            cancellation.Cancel();
            // Wait for extraction to stop writing before the caller removes staging.
            ((IAsyncResult)operation).AsyncWaitHandle.WaitOne();
            throw;
        }
        var executable = operation.GetAwaiter().GetResult();
        cancellation.Token.ThrowIfCancellationRequested();
        return executable;
    }

    public void Report(PreparationProgress value) => Interlocked.Exchange(ref pending, value);

    void Update(PreparationProgress progress)
    {
        if (lastStage != progress.Stage)
        {
            lastStage = progress.Stage;
            dialog.SetLine(1, InstallerText.Get(progress.Stage switch
            {
                "正在校验安装文件" => "Setup.VerifyFiles",
                "正在准备安装文件" => "Setup.PrepareFiles",
                "正在复核安装文件" => "Setup.RecheckFiles",
                _ => "Setup.FilesReady"
            }), false, 0);
        }
        dialog.SetLine(2, progress.File, true, 0);
        dialog.SetProgress((uint)progress.Percent, 100);
    }

    public void Dispose()
    {
        try { dialog.StopProgressDialog(); }
        finally { Marshal.FinalReleaseComObject(dialog); }
    }

    [ComImport, Guid("F8383852-FCD3-11D1-A6B9-006097DF5BD4")]
    class NativeProgressDialog { }

    [ComImport, Guid("EBBC7C04-315E-11D2-B62F-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IProgressDialog
    {
        void StartProgressDialog(nint parent, nint enableModeless, uint flags, nint reserved);
        void StopProgressDialog();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetAnimation(nint instance, uint resourceId);
        [PreserveSig]
        [return: MarshalAs(UnmanagedType.Bool)]
        bool HasUserCancelled();
        void SetProgress(uint completed, uint total);
        void SetProgress64(ulong completed, ulong total);
        void SetLine(uint line, [MarshalAs(UnmanagedType.LPWStr)] string text, [MarshalAs(UnmanagedType.Bool)] bool compactPath, nint reserved);
        void SetCancelMsg([MarshalAs(UnmanagedType.LPWStr)] string text, nint reserved);
    }
}
