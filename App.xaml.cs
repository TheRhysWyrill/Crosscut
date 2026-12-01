using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace CrossCut;

public partial class App : Application
{
    private static Mutex? _instanceLock;
    private static EventWaitHandle? _focusSignal;
    private static Thread? _focusWatch;

    private const string InstanceName = @"Local\CrossCut.SingleInstance";
    private const string FocusName = @"Local\CrossCut.Focus";

    /// <summary>Groups the window under the app's own icon in the Windows taskbar.</summary>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID(string appId);

    /// <summary>
    /// Gives the process the app's own taskbar identity, so its windows group
    /// under the icon the installer registered rather than the exe's path.
    /// </summary>
    public static void SetAppIdentity()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID("com.crosscut.app");
        }
        catch
        {
            // An older shell without the API simply groups by exe path.
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // The app was Cutwright before; carry that data folder over once, before
        // any settings, project or queue file is read.
        Core.AppPaths.MigrateLegacyData();
        SetAppIdentity();

        // One copy at a time: a second launch focuses the window that is already
        // open instead of starting a rival process over the same settings files.
        _instanceLock = new Mutex(true, InstanceName, out var isFirst);
        if (!isFirst)
        {
            // The window that is already open is the one the user meant to
            // reach, so a second launch hands it the foreground and exits.
            try
            {
                using var signal = EventWaitHandle.OpenExisting(FocusName);
                signal.Set();
            }
            catch
            {
                // An older copy has no signal to wake; it still keeps the lock.
            }

            Shutdown();
            return;
        }

        _focusSignal = new EventWaitHandle(false, EventResetMode.AutoReset, FocusName);
        _focusWatch = new Thread(() =>
        {
            while (_focusSignal.WaitOne())
            {
                Dispatcher.BeginInvoke(new Action(BringToFront));
            }
        })
        {
            IsBackground = true,
            Name = "CrossCut focus",
        };
        _focusWatch.Start();

        DispatcherUnhandledException += OnUnhandled;
        Core.AppUpdate.StartAutoCheck();

        // Cache pruning and the stale temp sweep run off the startup path, the
        // way `pruneCaches` and `sweepTemp` do in `server/media.mjs`.
        Task.Run(Core.Maintenance.Run);
        base.OnStartup(e);
    }

    /// <summary>Restores, raises and focuses the window a second launch asked for.</summary>
    private void BringToFront()
    {
        if (MainWindow is not { } window) return;

        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();

        // Windows will not hand the foreground to a background process, so the
        // window briefly claims the top of the z-order and gives it straight back.
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }

    private void OnUnhandled(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Cancelling preview work is routine (seeking, switching tracks, a newer
        // read replacing an older one), never something to interrupt with a
        // dialog. Every await that owns a token handles it; this is the net.
        if (e.Exception is OperationCanceledException or TaskCanceledException)
        {
            e.Handled = true;
            return;
        }

        MessageBox.Show(
            $"CrossCut hit an unexpected error.\n\n{e.Exception.Message}",
            "CrossCut",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _focusSignal?.Set();
        _focusSignal?.Dispose();
        _instanceLock?.Dispose();
        base.OnExit(e);
    }
}
