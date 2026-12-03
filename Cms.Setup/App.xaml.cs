using System;
using System.Threading;
using System.Windows;

namespace Cms.Setup;

/// <summary>
/// Start: one setup at a time on a PC. "/quiet" runs without a window (QuietRun: RMM tools and tests); otherwise the window.
/// Exit codes: 0 OK, 1 the install failed, 2 cancelled or not started, 3 (quiet mode) the server does not accept the
/// enrollment code, nothing was installed (Core/CodeCheck.RefusedExitCode).
/// </summary>
public partial class App : Application
{
    private Mutex? _single;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _single = new Mutex(true, @"Global\PcClubSetup", out var first);
        var quiet = QuietRun.IsQuiet(e.Args);
        if (!first)
        {
            if (!quiet) MessageBox.Show("Another PC Club setup runs on this PC. Wait until it ends.", "PC Club setup", MessageBoxButton.OK, MessageBoxImage.Information);
            else QuietRun.WriteAnotherSetupRuns(e.Args); // the reason in the /log= file (Windows test 2026-12-01, LOW 8)
            Shutdown(2);
            return;
        }
        if (quiet)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var code = QuietRun.RunAsync(e.Args).GetAwaiter().GetResult();
            Shutdown(code);
            return;
        }
        new MainWindow().Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _single?.ReleaseMutex(); } catch (ApplicationException) { }
        _single?.Dispose();
        base.OnExit(e);
    }
}
