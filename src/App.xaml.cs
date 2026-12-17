using System.Text;
using System.Windows;

namespace FrameForge;

public partial class App : System.Windows.Application
{
    Mutex? _single; // held while the app runs; installer/setup.iss checks the same name

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Last resort: leave a trace instead of vanishing. An unexpected UI error doesn't close the app.
        DispatcherUnhandledException += (_, a) =>
        {
            Engine.AppendFileLog("UNHANDLED: " + a.Exception);
            a.Handled = true;
            MessageBox.Show("Unexpected error:\n\n" + a.Exception.Message + "\n\nDetails are in %ProgramData%\\FrameForge\\logs.", "FrameForge", MessageBoxButton.OK, MessageBoxImage.Error);
            if (MainWindow is not { IsLoaded: true }) Shutdown(1); // failed while starting: there is no window to go back to
        };
        AppDomain.CurrentDomain.UnhandledException += (_, a) => Engine.AppendFileLog("FATAL: " + a.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, a) => { Engine.AppendFileLog("UNOBSERVED: " + a.Exception); a.SetObserved(); };

        bool Has(string arg) => e.Args.Any(a => a.Equals(arg, StringComparison.OrdinalIgnoreCase));
        bool quiet = Has("--quiet") || !Environment.UserInteractive;

        if (!TakeSingleInstance())
        {
            // Two instances would overwrite each other's backups.
            if (!quiet) MessageBox.Show("FrameForge is already running.", "FrameForge", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(2);
            return;
        }
        // Self-test (handy after building or for diagnosing another PC): FrameForge.exe --selftest [--quiet]
        // Exit code: 0 passed, 1 failed, 2 already running.
        if (Has("--selftest"))
        {
            var sb = new StringBuilder();
            // The result also goes to the %ProgramData%\FrameForge\logs log (works in headless sessions).
            void Both(string m) { sb.AppendLine(m); Engine.AppendFileLog("--selftest: " + m); }
            bool ok;
            try { Engine.Load(); ok = Engine.SelfTest(Both); }
            catch (Exception ex) { ok = false; Both("EXCEPTION: " + ex.Message); }
            if (!quiet) MessageBox.Show(sb.ToString(), ok ? "FrameForge · self-test passed" : "FrameForge · self-test found failures",
                MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            Shutdown(ok ? 0 : 1);
            return;
        }
        new MainWindow().Show();
    }

    bool TakeSingleInstance()
    {
        try { _single = new Mutex(true, @"Global\FrameForge-SingleInstance", out bool created); return created; }
        catch (UnauthorizedAccessException) { return false; } // held by another account
    }
}
