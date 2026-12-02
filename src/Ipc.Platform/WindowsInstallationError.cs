using System.ComponentModel;

namespace Ipc.Platform;

// Diagnostic copies only. Never serialize maintenance request/password payloads.
public sealed record WindowsInstallationError(string Type, string Message, int HResult, int? NativeErrorCode,
    string? Stage, string? Api, string? Stack, WindowsInstallationError? Cause, WindowsInstallationError? RecoveryFailure, string? DiagnosticWriteFailure = null)
{
    public static WindowsInstallationError Capture(Exception error) => Capture(error, 0);
    static WindowsInstallationError Capture(Exception error, int depth)
    {
        return new(error.GetType().FullName ?? error.GetType().Name, Safe(error.Message), error.HResult,
            NativeCode(error), error.Data["WindowsStage"] as string, error.Data["WindowsApi"] as string,
            Safe(error.StackTrace ?? ""), depth < 4 && error.InnerException is { } inner ? Capture(inner, depth + 1) : null,
            null,
            error.Data["DiagnosticWriteFailure"] is string diagnostic ? Safe(diagnostic) : null);
    }
    internal static int? NativeCode(Exception error) => error is Win32Exception native ? native.NativeErrorCode :
        error.InnerException is { } inner ? NativeCode(inner) : null;
    internal static string Safe(string value)
    {
        try { var protectedText = DiagnosticText.Protect(value); return protectedText[..Math.Min(protectedText.Length, 16000)]; }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return "诊断脱敏超时；原操作结果需核对。"; }
    }
}
