using System.Diagnostics;
using Ipc.Platform;

namespace Ipc.Presentation.Wpf;

public static class UiAsyncGuard
{
    public static void Run(Func<Task> action, Action<Exception> onError) => Observe(action, action.Method.Name, onError);

    public static void Run(Func<Task> action, string context) => Observe(action, context, null);

    // Execute synchronously up to the first await, then return to the Dispatcher.
    // Closing and input handlers can still set Cancel/Handled during the event.
    static async void Observe(Func<Task> action, string context, Action<Exception>? onError)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsNonFatal(error))
        {
            TraceFailure(context, error);
            try { onError?.Invoke(error); }
            catch (OperationCanceledException) { }
            catch (Exception feedbackError) when (IsNonFatal(feedbackError))
            {
                TraceFailure(context + " (feedback)", feedbackError);
            }
        }
    }

    static bool IsNonFatal(Exception error) => error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);

    static void TraceFailure(string context, Exception error)
    {
        try { Trace.TraceError("{0}: {1}", DiagnosticText.Protect(context), DiagnosticText.Protect(error.ToString())); }
        catch (Exception traceError) when (IsNonFatal(traceError))
        {
            // Trace listeners must not throw back into the Dispatcher.
        }
    }
}
