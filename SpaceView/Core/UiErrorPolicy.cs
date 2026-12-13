using System.Runtime.InteropServices;

namespace SpaceView.Core;

/// <summary>What to do with an exception that reached a UI-thread safety net.</summary>
internal enum UiErrorAction
{
    /// <summary>Log it and let the process end (out of memory and the like).</summary>
    Terminate,

    /// <summary>The main window was not up yet: tell the user and end the process.</summary>
    FailStartup,

    /// <summary>Log it, show a courtesy message in the status bar and carry on.</summary>
    Continue,
}

/// <summary>The decisions of the UI exception handlers, kept free of UI so they can be tested.</summary>
internal static class UiErrorPolicy
{
    public static bool IsFatal(Exception ex) =>
        ex is OutOfMemoryException or StackOverflowException or AccessViolationException or SEHException;

    public static UiErrorAction Classify(Exception ex, bool startupComplete) =>
        IsFatal(ex) ? UiErrorAction.Terminate
        : startupComplete ? UiErrorAction.Continue
        : UiErrorAction.FailStartup;

    /// <summary>The text of the message box shown when SpaceView cannot start.</summary>
    public static string StartupFailureMessage(Exception ex)
    {
        string reason = ex.Message;
        string text = $"SpaceView could not start.\n\n{reason}";
        if (reason.Contains("memory resources", StringComparison.OrdinalIgnoreCase))
            text += "\n\nRestarting Windows usually fixes this.";
        return text + "\n\nDetails are in spaceview.log.";
    }

    /// <summary>
    /// Makes WinForms hand exceptions from its callbacks (tray menu, clicks, window procedures) to <paramref name="onException"/>
    /// instead of showing its own error dialog. Must run before any WinForms control is created on the process.
    /// </summary>
    public static void InstallWinFormsGuard(Action<Exception> onException)
    {
        System.Windows.Forms.Application.SetUnhandledExceptionMode(System.Windows.Forms.UnhandledExceptionMode.CatchException);
        System.Windows.Forms.Application.ThreadException += (_, e) => onException(e.Exception);
    }
}
