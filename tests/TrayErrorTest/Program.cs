// Tests for the tray icon error handling: a failing popup must not escape the WinForms callbacks, other WinForms
// callback exceptions are logged without WinForms' own dialog, and the startup-vs-running decision.
// Run: dotnet run -c Release --project tests/TrayErrorTest   (prints PASS/FAIL lines, then ALL PASSED)
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using SpaceView;
using SpaceView.Core;
using SpaceView.Native;

namespace TrayErrorTest;

internal sealed class FakePopup : IHoverPopup
{
    public bool Visible;
    public int Shows, Hides, Refreshes, Closes;
    public bool ThrowOnShow, ThrowOnRefresh, ThrowOnHide, ThrowOnClose, ThrowOnNear;

    public bool IsVisible => Visible;

    public void Show()
    {
        Shows++;
        if (ThrowOnShow) throw new Win32Exception(8);
        Visible = true;
    }

    public void Hide()
    {
        Hides++;
        if (ThrowOnHide) throw new InvalidOperationException("hide failed");
        Visible = false;
    }

    public void Close()
    {
        Closes++;
        if (ThrowOnClose) throw new InvalidOperationException("close failed");
    }

    public void RefreshAndPositionNearCursor()
    {
        Refreshes++;
        if (ThrowOnRefresh) throw new Win32Exception(8);
    }

    public bool IsPointNearWindowOrAnchor(NtfsNative.POINT cursorPhysical, NtfsNative.POINT anchorPhysical)
    {
        if (ThrowOnNear) throw new InvalidOperationException("near failed");
        return true;
    }
}

/// <summary>A (hidden) WinForms control whose window procedure throws, like a failing WinForms callback.</summary>
internal sealed class ThrowingWindow : System.Windows.Forms.Control
{
    public const int WmThrow = 0x8000 + 1;
    public const int WmQuit = 0x8000 + 2;
    public bool CarriedOn;

    protected override void WndProc(ref System.Windows.Forms.Message m)
    {
        if (m.Msg == WmThrow)
            throw new InvalidOperationException("simulated failure in window procedure");
        if (m.Msg == WmQuit)
        {
            CarriedOn = true;
            System.Windows.Forms.Application.ExitThread();
            return;
        }
        base.WndProc(ref m);
    }
}

internal static class Program
{
    private static int _failures;
    private static readonly string TempDir = Path.Combine(Path.GetTempPath(), "TrayErrorTest-" + Environment.ProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private delegate bool EnumThreadWndProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint threadId, EnumThreadWndProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--child")
            return RunChild(guard: args[1] == "guard");

        Directory.CreateDirectory(TempDir);
        try
        {
            RunPopupTests();
            RunStartupDecisionTests();
            RunWinFormsTests();
        }
        finally
        {
            try { Directory.Delete(TempDir, recursive: true); } catch { }
        }

        Console.WriteLine(_failures == 0 ? "ALL PASSED" : $"{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    // ---- tray popup ----

    private sealed class Harness : IDisposable
    {
        public DateTime Now = new(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        public int Toggles;
        public int FactoryCalls;
        public readonly List<FakePopup> Created = new();
        public Func<FakePopup>? Make;
        public readonly TrayIconManager Manager;
        public readonly string LogPath;

        public Harness(string name)
        {
            LogPath = Path.Combine(TempDir, name + ".log");
            AppLog.Path = LogPath;
            Manager = new TrayIconManager(
                () => Toggles++, () => { }, () => { },
                () =>
                {
                    FactoryCalls++;
                    var popup = Make != null ? Make() : new FakePopup();
                    Created.Add(popup);
                    return popup;
                },
                () => Now);
        }

        public void Hover() => Manager.OnNotifyIconMouseMove(null, Mouse(System.Windows.Forms.MouseButtons.None));

        public void Click() => Manager.OnNotifyIconMouseClick(null, Mouse(System.Windows.Forms.MouseButtons.Left));

        public int LogCount(string text)
        {
            string log = File.Exists(LogPath) ? File.ReadAllText(LogPath) : "";
            int count = 0;
            for (int i = log.IndexOf(text, StringComparison.Ordinal); i >= 0; i = log.IndexOf(text, i + 1, StringComparison.Ordinal))
                count++;
            return count;
        }

        public bool TimerRunning()
        {
            var field = typeof(TrayIconManager).GetField("_hoverWatchTimer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            return ((System.Windows.Threading.DispatcherTimer)field.GetValue(Manager)!).IsEnabled;
        }

        public void Dispose() => Manager.Dispose();
    }

    private static System.Windows.Forms.MouseEventArgs Mouse(System.Windows.Forms.MouseButtons buttons) => new(buttons, 1, 0, 0, 0);

    private static void RunPopupTests()
    {
        Check("popup factory throwing Win32Exception(8): no throw, logged once, 5 s back-off, then recovers", () =>
        {
            using var h = new Harness("factory");
            bool failing = true;
            h.Make = () => failing ? throw new Win32Exception(8) : new FakePopup();

            h.Hover();
            h.Hover();
            h.Now += TimeSpan.FromSeconds(2);
            h.Hover();
            h.Now += TimeSpan.FromSeconds(2.9);
            h.Hover();
            bool quiet = h.FactoryCalls == 1 && h.LogCount("Tray popup failed") == 1 && !h.TimerRunning();
            bool loggedFully = h.LogCount("Win32Exception") >= 1;

            failing = false;
            h.Now += TimeSpan.FromSeconds(0.2); // 5.1 s after the failure
            h.Hover();
            bool recovered = h.FactoryCalls == 2 && h.Created[^1].Shows == 1 && h.Created[^1].Visible &&
                             h.LogCount("Tray popup failed") == 1 && h.TimerRunning();
            return quiet && loggedFully && recovered;
        });

        Check("popup created but failing in Show: discarded, closed, recreated after 5 s", () =>
        {
            using var h = new Harness("show");
            bool first = true;
            h.Make = () =>
            {
                var p = new FakePopup { ThrowOnShow = first };
                first = false;
                return p;
            };

            h.Hover();
            FakePopup broken = h.Created[0];
            h.Hover(); // within 5 s: nothing
            bool discarded = broken.Closes == 1 && h.FactoryCalls == 1 && h.LogCount("Tray popup failed") == 1;

            h.Now += TimeSpan.FromSeconds(5.1);
            h.Hover();
            return discarded && h.FactoryCalls == 2 && h.Created[1].Visible && h.Created[1].Refreshes == 1 &&
                   h.LogCount("Tray popup failed") == 1;
        });

        Check("popup failing in Refresh (and in Close): discarded, error logged, recreated after 5 s", () =>
        {
            using var h = new Harness("refresh");
            bool first = true;
            h.Make = () =>
            {
                var p = new FakePopup { ThrowOnRefresh = first, ThrowOnClose = first };
                first = false;
                return p;
            };

            h.Hover();
            bool discarded = h.Created[0].Closes == 1 && h.LogCount("Tray popup failed") == 1 && !h.TimerRunning();
            h.Now += TimeSpan.FromSeconds(5.1);
            h.Hover();
            return discarded && h.FactoryCalls == 2 && h.Created[1].Visible && h.TimerRunning();
        });

        Check("hover timer tick failing: no throw, popup discarded, timer stopped, recreated after 5 s", () =>
        {
            using var h = new Harness("tick");
            h.Hover();
            FakePopup popup = h.Created[0];
            popup.ThrowOnNear = true;
            h.Manager.OnHoverWatchTimerTick(null, EventArgs.Empty);
            bool discarded = popup.Closes == 1 && !h.TimerRunning() && h.LogCount("Tray popup watch failed") == 1;
            h.Hover(); // back-off
            bool waiting = h.FactoryCalls == 1;
            h.Now += TimeSpan.FromSeconds(5.1);
            h.Hover();
            return discarded && waiting && h.FactoryCalls == 2 && h.Created[1].Visible;
        });

        Check("left click still toggles the main window when hiding the popup fails", () =>
        {
            using var h = new Harness("click");
            h.Hover();
            FakePopup popup = h.Created[0];
            popup.ThrowOnHide = true;
            popup.ThrowOnClose = true;
            h.Click();
            bool toggled = h.Toggles == 1 && h.LogCount("Hiding the tray popup failed") == 1;

            // the next hover is not held back by the hide failure, and gets a fresh popup
            h.Hover();
            return toggled && h.FactoryCalls == 2 && h.Created[1].Visible;
        });

        Check("normal behaviour: shown once, refreshed after 2.5 s, hidden and toggled on click, nothing logged", () =>
        {
            using var h = new Harness("normal");
            h.Hover();
            FakePopup p = h.Created[0];
            h.Now += TimeSpan.FromSeconds(1);
            h.Hover();
            bool noRefresh = p.Shows == 1 && p.Refreshes == 1;
            h.Now += TimeSpan.FromSeconds(2);
            h.Hover(); // 3 s since the last refresh
            bool refreshed = p.Refreshes == 2 && p.Shows == 1;
            h.Click();
            return noRefresh && refreshed && !p.Visible && h.Toggles == 1 && h.FactoryCalls == 1 &&
                   !h.TimerRunning() && h.LogCount("ERROR") == 0;
        });
    }

    // ---- startup vs running ----

    private static void RunStartupDecisionTests()
    {
        Check("startup-vs-running decision", () =>
        {
            var ex = new InvalidOperationException("x");
            return UiErrorPolicy.Classify(ex, startupComplete: false) == UiErrorAction.FailStartup &&
                   UiErrorPolicy.Classify(ex, startupComplete: true) == UiErrorAction.Continue &&
                   UiErrorPolicy.Classify(new Win32Exception(8), startupComplete: true) == UiErrorAction.Continue &&
                   UiErrorPolicy.Classify(new Win32Exception(8), startupComplete: false) == UiErrorAction.FailStartup &&
                   UiErrorPolicy.Classify(new OutOfMemoryException(), startupComplete: true) == UiErrorAction.Terminate &&
                   UiErrorPolicy.Classify(new OutOfMemoryException(), startupComplete: false) == UiErrorAction.Terminate &&
                   UiErrorPolicy.Classify(new AccessViolationException(), startupComplete: true) == UiErrorAction.Terminate &&
                   UiErrorPolicy.Classify(new SEHException(), startupComplete: false) == UiErrorAction.Terminate;
        });

        Check("startup failure message mentions the reason and restarting Windows only for memory resources", () =>
        {
            string mem = UiErrorPolicy.StartupFailureMessage(
                new Win32Exception(8, "Not enough memory resources are available to process this command"));
            string other = UiErrorPolicy.StartupFailureMessage(new InvalidOperationException("Something else broke"));
            string wrapped = UiErrorPolicy.StartupFailureMessage(new InvalidOperationException("The invocation of the constructor failed",
                new Win32Exception(8, "Not enough memory resources are available to process this command")));
            return mem.Contains("could not start", StringComparison.OrdinalIgnoreCase) &&
                   mem.Contains("Not enough memory resources", StringComparison.Ordinal) &&
                   mem.Contains("Restarting Windows", StringComparison.Ordinal) &&
                   wrapped.Contains("Not enough memory resources", StringComparison.Ordinal) &&
                   wrapped.Contains("Restarting Windows", StringComparison.Ordinal) &&
                   other.Contains("Something else broke", StringComparison.Ordinal) &&
                   !other.Contains("Restarting Windows", StringComparison.Ordinal);
        });
    }

    // ---- real WinForms window procedure, in a child process (the exception mode is process-wide and one-shot) ----

    private static void RunWinFormsTests()
    {
        ChildResult withGuard = RunChildProcess("guard");
        Check("WinForms window procedure exception with the guard: logged, no dialog, thread carries on", () =>
            withGuard.ExitCode == 0 && withGuard.Stdout.Contains("CARRIED_ON") && !withGuard.Stdout.Contains("DIALOG_SHOWN") &&
            withGuard.Log.Contains("Unhandled WinForms exception") && withGuard.Log.Contains("simulated failure in window procedure"));

        ChildResult noGuard = RunChildProcess("noguard");
        Check("control: without the guard WinForms shows its own dialog (child ended by its watchdog, nothing logged)", () =>
            noGuard.ExitCode == 3 && noGuard.Stdout.Contains("DIALOG_SHOWN") && !noGuard.Stdout.Contains("CARRIED_ON") &&
            !noGuard.Log.Contains("simulated failure"));
    }

    private sealed record ChildResult(int ExitCode, string Stdout, string Log);

    private static ChildResult RunChildProcess(string mode)
    {
        string logPath = Path.Combine(TempDir, $"child-{mode}.log");
        var psi = new ProcessStartInfo(Environment.ProcessPath!, $"--child {mode}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["SPACEVIEW_LOG"] = logPath;

        using var process = Process.Start(psi)!; // a process this test started, so it may be killed
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine("stderr: " + e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        int exit;
        if (process.WaitForExit(20_000))
        {
            process.WaitForExit(); // flush the async readers
            exit = process.ExitCode;
        }
        else
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            lock (output) output.AppendLine("TEST TIMEOUT: child killed");
            exit = -1;
        }

        string stdout;
        lock (output) stdout = output.ToString();
        string log = File.Exists(logPath) ? File.ReadAllText(logPath) : "";

        Console.WriteLine($"      --- captured output of child '{mode}' (exit code {exit}) ---");
        foreach (string line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            Console.WriteLine("      | " + line.TrimEnd());
        foreach (string line in log.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(3))
            Console.WriteLine("      | log: " + (line.Length > 160 ? line[..160] + "..." : line.TrimEnd()));
        return new ChildResult(exit, stdout, log);
    }

    /// <summary>The child: a thread with a real WinForms window whose window procedure throws.</summary>
    [STAThread]
    private static int RunChild(bool guard)
    {
        Console.WriteLine($"child started, guard={guard}");
        uint uiThread = GetCurrentThreadId();
        ThrowingWindow window;
        try
        {
            if (guard)
                UiErrorPolicy.InstallWinFormsGuard(ex => AppLog.Error("Unhandled WinForms exception", ex));

            window = new ThrowingWindow();
            _ = window.Handle; // creates the hidden native window
        }
        catch (Exception ex)
        {
            Console.WriteLine($"SETUP_FAILED {ex.GetType().Name}: {ex.Message}");
            return 4;
        }

        // Watchdog: a visible window on the UI thread is WinForms' error dialog; end the process (and so the dialog)
        var watchdog = new Thread(() =>
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                bool dialog = false;
                EnumThreadWindows(uiThread, (h, _) => dialog |= IsWindowVisible(h), IntPtr.Zero);
                if (dialog)
                {
                    Console.WriteLine("DIALOG_SHOWN");
                    Console.Out.Flush();
                    Environment.Exit(3);
                }
                Thread.Sleep(25);
            }
            Console.WriteLine("CHILD_TIMEOUT");
            Console.Out.Flush();
            Environment.Exit(2);
        }) { IsBackground = true };
        watchdog.Start();

        // Later, well after the failure, ask the window to end the message loop: proves the loop kept going
        IntPtr handle = window.Handle;
        new Thread(() =>
        {
            Thread.Sleep(1500);
            PostMessage(handle, ThrowingWindow.WmQuit, IntPtr.Zero, IntPtr.Zero);
        }) { IsBackground = true }.Start();

        PostMessage(handle, ThrowingWindow.WmThrow, IntPtr.Zero, IntPtr.Zero);
        System.Windows.Forms.Application.Run();

        if (window.CarriedOn)
            Console.WriteLine("CARRIED_ON");
        return window.CarriedOn ? 0 : 5;
    }

    private static void Check(string name, Func<bool> test)
    {
        bool ok;
        try { ok = test(); }
        catch (Exception ex) { Console.WriteLine($"      exception: {ex.GetType().Name}: {ex.Message}"); ok = false; }
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}: {name}");
        if (!ok) _failures++;
    }
}
