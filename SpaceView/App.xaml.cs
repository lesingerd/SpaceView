using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using SpaceView.Core;
using SpaceView.Models;

namespace SpaceView;

public partial class App : System.Windows.Application
{
    /// <summary>Command-line options (drives to scan, instance to wait for); set before the main window is created.</summary>
    public static StartupOptions StartupOptions { get; private set; } = StartupOptions.Empty;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Register the safety nets first so a failure while the window is built is logged too.
        // WinForms (the tray icon) must be told before any of its controls exist: without this an exception in one of its
        // callbacks shows WinForms' own error dialog, which can fail as well and then kills the process unlogged.
        UiErrorPolicy.InstallWinFormsGuard(OnWinFormsException);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error($"Unhandled exception (terminating={args.IsTerminating})", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        // Create the shared brushes here, on the UI thread, before anything starts background work
        UsageBrushes.Initialize();

        StartupOptions = StartupOptions.Parse(e.Args);

        AppLog.Info($"SpaceView {VersionText()} started; elevated={ElevationHelper.IsElevated}; " +
                    $"args=[{string.Join(' ', e.Args)}]; OS {Environment.OSVersion.Version}");

        base.OnStartup(e);
        PageFileViewModel.StartBackgroundRefresh();
        FreeSpaceMonitor.Shared.Start();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        PageFileViewModel.StopBackgroundRefresh();
        FreeSpaceMonitor.Shared.Stop();
        AppLog.Info($"SpaceView exiting (exit code {e.ApplicationExitCode})");
        base.OnExit(e);
    }

    private static string VersionText()
    {
        try
        {
            return Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                   ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    private volatile bool _startupComplete;
    private bool _startupFailed; // UI thread only

    /// <summary>Called when the main window has finished loading; later UI errors are survivable.</summary>
    internal static void MarkStartupComplete()
    {
        if (Current is App app)
            app._startupComplete = true;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) =>
        e.Handled = HandleUiException("Unhandled UI exception", e.Exception);

    private void OnWinFormsException(Exception ex)
    {
        if (!HandleUiException("Unhandled WinForms exception", ex))
            Environment.FailFast("Fatal WinForms exception", ex); // WinForms would otherwise go on
    }

    /// <summary>Logs the exception and applies the policy; returns true when the app carries on (handled).</summary>
    private bool HandleUiException(string source, Exception ex)
    {
        AppLog.Error(source, ex);
        switch (UiErrorPolicy.Classify(ex, _startupComplete))
        {
            case UiErrorAction.Terminate:
                return false; // not handled: the process ends, as it would without the handler

            case UiErrorAction.FailStartup:
                if (_startupFailed)
                    return true; // the message box below pumps messages: an error raised meanwhile is only logged
                _startupFailed = true;
                try
                {
                    System.Windows.MessageBox.Show(UiErrorPolicy.StartupFailureMessage(ex), "SpaceView",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch (Exception boxEx)
                {
                    AppLog.Error("Could not show the startup failure message", boxEx); // may fail for the same reason
                }
                AppLog.Info("SpaceView exiting: startup failed");
                Environment.Exit(1);
                return true;

            default:
                try
                {
                    if (MainWindow is MainWindow window)
                        window.StatusTextBlock.Text = $"An unexpected error was handled: {ex.Message} (see spaceview.log)";
                }
                catch
                {
                    // The status bar is only a courtesy
                }
                return true;
        }
    }
}
