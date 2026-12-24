namespace Mem;

internal static class Program
{
    // Single instance: a second launch shows the running window and
    // exits, so tray icons, Ctrl+Shift+M and port 8765 never collide
    // between copies (the recurring pain when swapping versions).
    private const string MutexName = @"Local\Mem.SingleInstance";
    private const string ShowEventName = @"Local\Mem.ShowWindow";
    private static Mutex? _mutex;
    private static EventWaitHandle? _showEvent;
    private static RegisteredWaitHandle? _showWait;

    private static bool IsElevated()
    {
        try
        {
            using var identity =
                System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        // PerMonitorV2: the window and the embedded WebView2 render at
        // each monitor's real scale instead of being bitmap-stretched by
        // Windows (which made text, especially Arabic, look blurry).
        // The WinForms WebView2 control then sets its controller
        // RasterizationScale to the monitor scale and tracks changes.
        // Global failure handling: log locally with a human message
        // instead of dying silently (a crash mid-session must at
        // least leave evidence). No secrets are logged.
        Application.SetUnhandledExceptionMode(
            UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            string crashId = CrashLog.Write("ui-thread", e.Exception);
            try
            {
                MessageBox.Show(
                    "Mem hit an unexpected error and logged it to:\r\n" +
                    CrashLog.FilePath +
                    $"\r\nRun {CrashLog.CorrelationId}, crash {crashId}." +
                    "\r\n\r\nControl state was not changed by this error. " +
                    "If Mem misbehaves, exit from the tray menu and reopen it.",
                    "Mem", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch
            {
                // Dialog itself failed; the log entry already exists.
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                CrashLog.Write("app-domain", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write("background-task", e.Exception);
            e.SetObserved();
        };
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        // Item 41 — native WinForms dark mode (.NET 10): stock controls
        // (checkboxes, text boxes, menus, dialogs) follow Mem's dark
        // shell instead of flashing light. Owner-drawn surfaces keep
        // the Theme palette, and High Contrast always wins: when the
        // user chose it in Windows, Mem defers to system colours.
        // Visual proof needs the owner's Windows (DPI/HC matrix).
        try
        {
            Application.SetColorMode(SystemInformation.HighContrast
                ? SystemColorMode.System
                : SystemColorMode.Dark);
        }
        catch
        {
            // Older Windows without colour-mode support: the owner-
            // drawn dark theme still applies everywhere it did before.
        }
        Application.EnableVisualStyles();
        // Item 46/49: honour the minidump opt-in from the first crash
        // on, and enforce safe retention rules once at startup.
        try
        {
            CrashLog.MinidumpEnabled = AppSettings.Load().CrashMinidump;
            LocalDataInventory.PruneExpired();
        }
        catch
        {
            // Best-effort; MainForm loads settings again for real.
        }
        Application.SetCompatibleTextRenderingDefault(false);
        // --minimized is used by the optional start-with-Windows entry:
        // Mem starts in the tray with control off.
        bool startMinimized = args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        // --restarted-admin is passed only by our own "Restart as
        // administrator": the old copy is closing, so this copy waits
        // briefly to take over the single-instance lock instead of
        // signalling the dying window and exiting.
        // Honored only from an actually elevated copy: a plain
        // launch passing the flag cannot bypass single-instance.
        bool restartedAdmin = IsElevated() && args.Any(a =>
            a.Equals("--restarted-admin", StringComparison.OrdinalIgnoreCase));

        _mutex = new Mutex(initiallyOwned: false, MutexName, out bool createdNew);
        bool owned;
        try
        {
            owned = restartedAdmin
                ? _mutex.WaitOne(TimeSpan.FromSeconds(5))
                : _mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            owned = true; // previous copy died holding it; we own it now
        }
        // If the old copy never releases, do not run two copies:
        // fall through to signalling it and exit.
        if (!owned)
        {
            // Another copy is running: ask it to show itself (unless
            // this was a start-with-Windows launch, which stays quiet)
            // and exit without opening anything.
            if (!startMinimized)
            {
                try
                {
                    using var signal = EventWaitHandle.OpenExisting(ShowEventName);
                    signal.Set();
                }
                catch
                {
                    // The running copy may be elevated (different ACL);
                    // exiting quietly is still the right behaviour.
                }
            }
            return;
        }

        var form = new MainForm(startMinimized);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset,
            ShowEventName);
        _showWait = ThreadPool.RegisterWaitForSingleObject(_showEvent,
            (_, _) =>
            {
                try
                {
                    if (!form.IsDisposed && form.IsHandleCreated)
                        form.BeginInvoke(form.ShowFromSecondInstance);
                }
                catch
                {
                    // Form is closing; nothing to show.
                }
            }, null, Timeout.Infinite, executeOnlyOnce: false);
        try
        {
            Application.Run(form);
        }
        finally
        {
            _showWait?.Unregister(null);
            _showEvent?.Dispose();
            try { _mutex.ReleaseMutex(); } catch { /* not owned */ }
            _mutex.Dispose();
        }
    }
}
