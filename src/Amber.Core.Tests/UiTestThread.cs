using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Headless;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Amber.Core.Tests.UiTestFramework", "Amber.Core.Tests")]

namespace Amber.Core.Tests;

public sealed class UiTestFramework : XunitTestFramework
{
    // Start before discovery or execution, but outside the CLR module-initialization lock.
    public UiTestFramework(IMessageSink messages) : base(messages) => UiTestThread.EnsureStarted();
}

/// <summary>
/// 测试里要用 Avalonia 的东西（Dispatcher.UIThread、文字排版）都放到这一个 STA 线程上跑。
/// Avalonia 的界面线程是进程级的、只认第一个用到它的线程；别的测试（比如换语言时 Post 到界面线程）可能先碰到它，
/// 所以测试框架在发现或运行用例之前就在这个线程上初始化渲染平台（不开窗口、不启动启动器），初始化完才开始跑测试。
/// </summary>
internal static class UiTestThread
{
    private static readonly BlockingCollection<Action> Work = [];
    private static readonly Lazy<Task> Startup = new(Start);
    /// <summary>The test whose action is running on the UI thread right now, so a timeout can name the one that hangs.</summary>
    private static volatile string? _running;

    internal static void EnsureStarted() => Startup.Value.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();

    private static Task Start()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                AppBuilder.Configure<Application>()
                    .UseHeadless(new AvaloniaHeadlessPlatformOptions())
                    .SetupWithoutStarting();
            }
            catch (Exception ex) { ready.SetException(ex); return; }
            ready.SetResult();
            foreach (var action in Work.GetConsumingEnumerable()) action();
        }) { IsBackground = true, Name = "Avalonia test UI thread" };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    /// <summary>在界面线程上运行 action 并等它结束；超时算失败（多半是布局死循环）。</summary>
    public static void Run(Action action, int timeoutSeconds = 30,
        [CallerMemberName] string caller = "", [CallerFilePath] string callerFile = "")
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Work.Add(() =>
        {
            _running = $"{Path.GetFileNameWithoutExtension(callerFile)}.{caller}";
            try { action(); done.SetResult(); }
            catch (Exception ex) { done.SetException(ex); }
            finally { _running = null; }
        });
        if (Task.WaitAny([done.Task], TimeSpan.FromSeconds(timeoutSeconds)) < 0)
            throw new TimeoutException($"UI test {caller} timed out (running: {_running ?? "nothing"}).");
        done.Task.GetAwaiter().GetResult();
    }
}
