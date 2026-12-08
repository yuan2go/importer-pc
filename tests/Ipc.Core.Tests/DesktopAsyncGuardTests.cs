using System.Text.RegularExpressions;
using Ipc.Presentation.Wpf;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class DesktopAsyncGuardTests : CoreRegression
{
    [TestMethod]
    public void NoUnprotectedAsyncVoidInDesktopEventHandlers()
    {
        var src = Path.Combine(RepositoryRoot(), "src");
        var unguarded = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(src, file).Replace('\\', '/'))
            .Where(path => !path.Split('/').Any(part => part is "bin" or "obj" or ".artifacts"))
            .Where(path => path != "Ipc.Presentation.Wpf/UiAsyncGuard.cs")
            .Where(path => Regex.IsMatch(File.ReadAllText(Path.Combine(src, path)),
                @"\basync\s+void\b|\+=\s*async\b|\bnew\s+(?:Action|RoutedEventHandler|EventHandler)\s*\(\s*async\b"))
            .ToArray();

        CollectionAssert.AreEqual(Array.Empty<string>(), unguarded);
    }

    [TestMethod]
    public async Task FeedbackReceivesSynchronousAndAsynchronousFailures()
    {
        var expected = new InvalidOperationException("event fault");
        Exception? synchronous = null;
        UiAsyncGuard.Run(() => throw expected, error => synchronous = error);
        Assert.AreSame(expected, synchronous);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var feedback = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        UiAsyncGuard.Run(() => completion.Task, error => feedback.SetResult(error));
        Assert.IsFalse(feedback.Task.IsCompleted);
        completion.SetException(expected);
        Assert.AreSame(expected, await feedback.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    public void CancellationDoesNotNotifyFeedback()
    {
        var notified = false;
        UiAsyncGuard.Run(() => Task.FromCanceled(new CancellationToken(canceled: true)), _ => notified = true);
        Assert.IsFalse(notified);
    }
}
