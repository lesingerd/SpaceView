// Regression test for the window-class atom leak: view models must not create WPF objects (brushes) on
// background threads, because that creates a Dispatcher and a hidden HwndWrapper window class per thread.
// Run: dotnet run -c Release --project tests/AtomLeakTest   (prints PASS/FAIL lines, then ALL PASSED)
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Threading;
using SpaceView.Core;
using SpaceView.Models;

namespace AtomLeakTest;

internal static class Program
{
    private static int _failures;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClipboardFormatNameW(uint format, StringBuilder name, int maxCount);

    [STAThread]
    private static int Main()
    {
        UsageBrushes.Initialize(); // on the main (UI) thread, as App.OnStartup does

        Check("DriveItemViewModel on a new thread creates no Dispatcher", () =>
        {
            string root = Path.GetPathRoot(Environment.SystemDirectory)!;
            return OnNewThread(() =>
            {
                var vm = new DriveItemViewModel(new DriveInfo(root));
                _ = vm.BarBrush;
                return HasDispatcher();
            }) == false;
        });

        Check("TreeRowViewModel (as LoadChildRows builds it) on a new thread creates no Dispatcher", () =>
        {
            var store = new FileSystemStore(@"C:\");
            store.AddNode(0, "file.bin", 100, 0, false);
            var session = new DriveSession(@"C:\");
            return OnNewThread(() =>
            {
                var page = new List<NodeSnapshot>();
                store.GetChildPage(0, 0, 10, page);
                var rows = new List<TreeRowViewModel>();
                foreach (NodeSnapshot child in page)
                    rows.Add(new TreeRowViewModel(session, store, child, 1));
                _ = rows[0].PercentBarBrush;
                return rows.Count == 1 && !HasDispatcher();
            });
        });

        Check("control: a SolidColorBrush on a new thread does create a Dispatcher", () =>
            OnNewThread(() =>
            {
                _ = new SolidColorBrush(Colors.Red);
                return HasDispatcher();
            }));

        Check("drive usage brush colours and thresholds", () =>
            BrushIs(UsageBrushes.ForDriveUsage(89.9), 245, 158, 11) &&
            BrushIs(UsageBrushes.ForDriveUsage(90.0), 239, 68, 68) &&
            BrushIs(UsageBrushes.ForDriveUsage(74.9), 56, 189, 248) &&
            BrushIs(UsageBrushes.ForDriveUsage(75.0), 245, 158, 11) &&
            BrushIs(UsageBrushes.ForDriveUsage(0), 56, 189, 248) &&
            BrushIs(UsageBrushes.Cached, 71, 85, 105));

        Check("percent-of-parent brush colours and thresholds", () =>
            BrushIs(UsageBrushes.ForPercentOfParent(9.9), 52, 211, 153) &&
            BrushIs(UsageBrushes.ForPercentOfParent(10.0), 56, 189, 248) &&
            BrushIs(UsageBrushes.ForPercentOfParent(24.9), 56, 189, 248) &&
            BrushIs(UsageBrushes.ForPercentOfParent(25.0), 245, 158, 11) &&
            BrushIs(UsageBrushes.ForPercentOfParent(49.9), 245, 158, 11) &&
            BrushIs(UsageBrushes.ForPercentOfParent(50.0), 244, 63, 94));

        Check("no HwndWrapper atoms are added by 50 drive enumerations", () =>
        {
            string prefix = $"HwndWrapper[{AppDomain.CurrentDomain.FriendlyName};";
            int before = CountAtoms(prefix);
            for (int i = 0; i < 50; i++)
                DriveItemViewModel.GetReadyDrivesAsync().GetAwaiter().GetResult();
            Thread.Sleep(500);
            int after = CountAtoms(prefix);
            Console.WriteLine($"      atoms matching '{prefix}': before={before}, after={after}");
            return after <= before;
        });

        if (_failures == 0)
        {
            Console.WriteLine("ALL PASSED");
            return 0;
        }
        Console.WriteLine($"{_failures} FAILED");
        return 1;
    }

    private static void Check(string name, Func<bool> test)
    {
        bool ok;
        try { ok = test(); }
        catch (Exception ex) { Console.WriteLine($"      exception: {ex.GetType().Name}: {ex.Message}"); ok = false; }
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}: {name}");
        if (!ok) _failures++;
    }

    /// <summary>Runs on a fresh dedicated thread (never the pool, never the UI thread).</summary>
    private static T OnNewThread<T>(Func<T> work)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { error = ex; }
        });
        thread.Start();
        thread.Join();
        if (error != null) throw new InvalidOperationException("worker thread failed", error);
        return result;
    }

    // Dispatcher.FromThread does not create a Dispatcher (Dispatcher.CurrentDispatcher would).
    private static bool HasDispatcher() => Dispatcher.FromThread(Thread.CurrentThread) != null;

    private static bool BrushIs(SolidColorBrush b, byte r, byte g, byte bl) =>
        b.IsFrozen && b.Color.R == r && b.Color.G == g && b.Color.B == bl && b.Color.A == 255;

    private static int CountAtoms(string namePrefix)
    {
        int count = 0;
        var sb = new StringBuilder(256);
        for (uint atom = 0xC000; atom <= 0xFFFF; atom++)
        {
            if (GetClipboardFormatNameW(atom, sb, sb.Capacity) > 0 && sb.ToString().Contains(namePrefix, StringComparison.Ordinal))
                count++;
        }
        return count;
    }
}
