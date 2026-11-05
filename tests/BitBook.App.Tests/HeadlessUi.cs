// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

namespace BitBook.App.Tests;

/// <summary>
/// One headless Avalonia app for the whole test run, with Skia drawing so frames can be captured (TODO 4.3d). Tests that
/// touch controls run on its UI thread through <see cref="RunAsync"/>.
/// </summary>
public static class HeadlessUi
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(HeadlessUi)));

    /// <summary>The app, as the session builds it (the session finds this method by name).</summary>
    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<BitBookApplication>()
            .UseSkia()
            .WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    /// <summary>Runs <paramref name="test"/> on the UI thread.</summary>
    public static Task RunAsync(Func<Task> test)
    {
        return Session.Value.Dispatch(test, TestContext.Current.CancellationToken);
    }

    /// <summary>Lets layout, bindings and posted work settle.</summary>
    public static void Settle()
    {
        for (int i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }
}
