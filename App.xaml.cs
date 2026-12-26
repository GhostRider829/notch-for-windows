using System.Windows;

namespace Notch;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length > 1 && e.Args[0].StartsWith("--test-"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Shutdown(await SelfTest.RunAsync(e.Args));
            return;
        }

        if (e.Args.Length == 2 && e.Args[0] == "--watch" && int.TryParse(e.Args[1], out int watched))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await CrashWatch.RunAsync(watched);
            Shutdown();
            return;
        }

        // Only one notch at a time.
        _singleInstance = new Mutex(true, Environment.GetEnvironmentVariable("NOTCH_DIR") is { Length: > 0 } ? "Notch.SingleInstance.Custom" : "Notch.SingleInstance", out bool isNew);
        if (!isNew)
        {
            Shutdown();
            return;
        }
        // Crash paths put the lid action back. A hard kill can't be caught: the next start restores it (LidGuard.RecoverStale).
        DispatcherUnhandledException += (_, _) => LidGuard.RestoreCurrent();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => LidGuard.RestoreCurrent();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => LidGuard.RestoreCurrent();
        base.OnStartup(e);
        new MainWindow().Show();
        CrashWatch.Start();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        LidGuard.RestoreCurrent();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LidGuard.RestoreCurrent();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
