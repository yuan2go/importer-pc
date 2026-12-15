using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static class InstallerNativeChecks
{
    // Count even children that exit between UI polls. This job owns only this test's installer tree.
    internal static SafeFileHandle Track(Process shell)
    {
        var job = CreateJobObjectW(0, null);
        if (!job.IsInvalid && AssignProcessToJobObject(job, shell.SafeHandle)) return job;
        var error = new Win32Exception();
        job.Dispose();
        throw error;
    }

    internal static int ProcessCount(SafeFileHandle job)
    {
        if (!QueryInformationJobObject(job, 1, out Accounting counts, Marshal.SizeOf<Accounting>(), 0))
            throw new Win32Exception();
        return counts.TotalProcesses;
    }

    internal static Process? FindChild(SafeFileHandle job, int shellPid)
    {
        // JobObjectBasicProcessIdList. A third process is already a failed handoff.
        if (!QueryInformationJobObject(job, 3, out ProcessIds ids, Marshal.SizeOf<ProcessIds>(), 0))
            throw new Win32Exception();
        if (ids.Count < 2) return null;
        if (ids.First != shellPid && ids.Second != shellPid) throw new InvalidOperationException("Installer is no longer in its job.");
        return Process.GetProcessById(checked((int)(ids.First == shellPid ? ids.Second : ids.First)));
    }

    // Windows 11 hosts Cancel under DirectUIHWND/CtrlNotifySink with ID 0, beside a hidden Pause.
    // Never send a click to an error box, an unrelated window, or an ambiguous progress dialog.
    internal static string? ClickPreparationCancel(int pid)
    {
        nint button = 0;
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != pid || !IsWindowVisible(window) || ClassName(window) != "#32770") return true;
            var progress = false;
            var buttons = new List<nint>();
            EnumChildWindows(window, (child, _) =>
            {
                if (!IsWindowVisible(child)) return true;
                switch (ClassName(child))
                {
                    case "msctls_progress32": progress = true; break;
                    case "Button" when IsWindowEnabled(child): buttons.Add(child); break;
                }
                return true;
            }, 0);
            if (!progress || buttons.Count != 1) return true;
            button = buttons[0];
            return false;
        }, 0);
        if (button == 0) return null;
        var label = new StringBuilder(128);
        GetWindowTextW(button, label, label.Capacity);
        GetWindowThreadProcessId(button, out var buttonOwner);
        if (buttonOwner != pid || !IsWindowVisible(button) || !IsWindowEnabled(button)) return null;
        if (!PostMessageW(button, 0x00F5, 0, 0)) throw new Win32Exception(); // BM_CLICK
        return label.ToString();
    }

    static string ClassName(nint window)
    {
        var name = new StringBuilder(128);
        GetClassNameW(window, name, name.Capacity);
        return name.ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessIds
    {
        public int Assigned, Count;
        public nint First, Second;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Accounting
    {
        public long UserTime, KernelTime, PeriodUserTime, PeriodKernelTime;
        public int PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    delegate bool WindowVisitor(nint window, nint parameter);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObjectW(nint security, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool QueryInformationJobObject(SafeFileHandle job, int info, out Accounting counts, int size, nint returned);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool QueryInformationJobObject(SafeFileHandle job, int info, out ProcessIds ids, int size, nint returned);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowVisitor visitor, nint state);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(nint parent, WindowVisitor visitor, nint state);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint window, StringBuilder value, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(nint window, StringBuilder value, int capacity);
    [DllImport("user32.dll", SetLastError = true)] static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
}
