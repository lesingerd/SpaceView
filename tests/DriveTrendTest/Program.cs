// Tests for the drive trends and the free space notice: history windows, shift detection, sampling with a hung drive,
// wording, and reuse of the notice window. No drive is written to and no window is shown.
// Run: dotnet run -c Release --project tests/DriveTrendTest   (prints PASS/FAIL lines, then ALL PASSED)
//      dotnet run -c Release --project tests/DriveTrendTest -- --render <dir>   (PNGs of the popup and the notice)
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SpaceView;
using SpaceView.Core;
using SpaceView.Models;

namespace DriveTrendTest;

internal sealed class FakeNotice : IFreeSpaceNotice
{
    public readonly List<NoticeContent> Presented = new();
    public int Dismisses, Closes;
    public bool ThrowOnPresent;

    public void Present(NoticeContent content)
    {
        if (ThrowOnPresent) throw new InvalidOperationException("present failed");
        Presented.Add(content);
    }

    public void Dismiss() => Dismisses++;
    public void Close() => Closes++;
}

internal static class Program
{
    private const long MB = 1L << 20;
    private const long GB = 1L << 30;
    private static int _failures;
    private static readonly string TempDir = Path.Combine(Path.GetTempPath(), "DriveTrendTest-" + Environment.ProcessId);
    private static readonly CultureInfo EnUs = CultureInfo.GetCultureInfo("en-US");

    [STAThread]
    private static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = EnUs;
        Directory.CreateDirectory(TempDir);
        AppLog.Path = Path.Combine(TempDir, "test.log");
        UsageBrushes.Initialize(); // on the UI thread, as App.OnStartup does

        if (args.Length == 2 && args[0] == "--render")
        {
            Render(Path.GetFullPath(args[1]));
            return 0;
        }

        try
        {
            HistoryTests();
            DetectorTests();
            MonitorTests();
            TextTests();
            NotifierTests();
            WindowTests();
        }
        finally
        {
            try { Directory.Delete(TempDir, recursive: true); } catch { }
        }

        Console.WriteLine(_failures == 0 ? "ALL PASSED" : $"{_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    // ---- history ----

    private sealed class Feed
    {
        public long Ms = 1_000_000;
        public long Total = 1000 * GB;
        public long Free = 500 * GB;
        public readonly FreeSpaceHistory History;

        public Feed() => History = new FreeSpaceHistory(() => Ms);

        /// <summary>Samples every 10 s for the given time, using this much more space per sample.</summary>
        public void Run(TimeSpan time, long usedPerSample = 0)
        {
            for (int i = 0; i < (int)(time.TotalSeconds / 10); i++)
            {
                Ms += 10_000;
                Free -= usedPerSample;
                History.Add(@"C:\", Total, Free);
            }
        }

        public DriveTrend Trend => History.TryGetTrend(@"C:\")!;
    }

    private static void HistoryTests()
    {
        Check("history: unknown drive, and under 30 s is not available", () =>
        {
            var f = new Feed();
            bool unknown = f.History.TryGetTrend(@"C:\") == null;
            f.Run(TimeSpan.FromSeconds(30)); // three samples cover 20 s
            bool short20 = f.Trend.Short == null && f.Trend.Long == null;
            f.Run(TimeSpan.FromSeconds(10));
            return unknown && short20 && f.Trend.Short?.Span == TimeSpan.FromSeconds(30);
        });

        Check("history: changes over 5 min and 1 h with full history", () =>
        {
            var f = new Feed();
            f.Run(TimeSpan.FromMinutes(70), usedPerSample: 10 * MB);
            DriveTrend t = f.Trend;
            return t.Short == new SpaceChange(300 * MB, TimeSpan.FromMinutes(5)) &&
                   t.Long == new SpaceChange(3600 * MB, TimeSpan.FromHours(1)) &&
                   t.Points.Length == 361 && t.Points[0].AgeMs == 3_600_000 && t.Points[^1].AgeMs == 0 &&
                   t.Points[^1].UsedBytes == f.Total - f.Free;
        });

        Check("history: short history reports the span actually covered", () =>
        {
            var f = new Feed();
            f.Run(TimeSpan.FromMinutes(12) + TimeSpan.FromSeconds(10), usedPerSample: MB);
            DriveTrend t = f.Trend;
            return t.Short?.Span == TimeSpan.FromMinutes(5) && t.Long == new SpaceChange(72 * MB, TimeSpan.FromMinutes(12));
        });

        Check("history: the ring wraps without growing and stays correct", () =>
        {
            var f = new Feed();
            f.Run(TimeSpan.FromHours(10), usedPerSample: MB);
            return f.History.SampleCount(@"C:\") == FreeSpaceHistory.Capacity &&
                   f.Trend.Long == new SpaceChange(360 * MB, TimeSpan.FromHours(1));
        });

        Check("history: after a sleep, old samples do not pass for the last 5 minutes", () =>
        {
            var f = new Feed();
            f.Run(TimeSpan.FromMinutes(10));
            f.Ms += 20 * 60_000;
            f.Free -= 3 * GB;
            f.History.Add(@"C:\", f.Total, f.Free);
            bool nothingYet = f.Trend.Short == null && f.Trend.Long?.UsedDelta == 3 * GB;
            f.Run(TimeSpan.FromMinutes(1));
            return nothingYet && f.Trend.Short == new SpaceChange(0, TimeSpan.FromMinutes(1));
        });

        Check("history: a drive that stopped answering has no figures", () =>
        {
            var f = new Feed();
            f.Run(TimeSpan.FromMinutes(10));
            f.Ms += 61_000;
            return f.Trend.Short == null && f.Trend.Long == null && f.Trend.Points.Length > 0;
        });

        Check("history: a changed total size starts over", () =>
        {
            var f = new Feed();
            f.Run(TimeSpan.FromMinutes(10));
            f.Total = 2000 * GB;
            f.Run(TimeSpan.FromSeconds(10));
            return f.History.SampleCount(@"C:\") == 1 && f.Trend.Short == null;
        });

        Check("history: drives gone for over an hour are dropped", () =>
        {
            var f = new Feed();
            f.History.Add(@"E:\", GB, 0);
            f.Run(TimeSpan.FromMinutes(59));
            f.History.Prune();
            bool kept = f.History.DriveCount == 2;
            f.Run(TimeSpan.FromMinutes(2));
            f.History.Prune();
            return kept && f.History.DriveCount == 1 && f.History.TryGetTrend(@"E:\") == null;
        });
    }

    // ---- shift detection ----

    private sealed class Watch
    {
        private static readonly DateTime Base = new(2030, 1, 1, 14, 0, 0);
        public long Ms;
        public long Total = 1000 * GB;
        public long Free = 500 * GB;
        private readonly FreeSpaceShiftDetector _detector = new(@"C:\");
        public readonly List<(long Ms, FreeSpaceShift Shift)> Reports = new();

        public Watch() => Sample(0);

        public static DateTime At(long ms) => Base.AddMilliseconds(ms);

        /// <summary>One sample after the given seconds, with free space changed by delta.</summary>
        public void Sample(long delta, int seconds = 10)
        {
            Ms += seconds * 1000;
            Free += delta;
            if (_detector.Add(Ms, At(Ms), Total, Free) is { } shift)
                Reports.Add((Ms, shift));
        }

        public void Quiet(int samples)
        {
            for (int i = 0; i < samples; i++)
                Sample(0);
        }
    }

    private static void DetectorTests()
    {
        Check("detector: a large delete is reported once settled, with times and free space", () =>
        {
            var w = new Watch();
            w.Quiet(3);                 // t = 40 s
            w.Sample(8 * GB);           // 50 s
            w.Sample(4 * GB);           // 60 s: last active
            w.Quiet(2);
            bool waiting = w.Reports.Count == 0;
            w.Quiet(1);                 // 90 s: 30 s of quiet
            w.Quiet(10);
            if (!waiting || w.Reports.Count != 1)
                return false;
            var (ms, s) = w.Reports[0];
            return ms == 90_000 && s == new FreeSpaceShift(@"C:\", 12 * GB, Watch.At(40_000), Watch.At(60_000), 512 * GB);
        });

        Check("detector: keeps waiting while changes go on", () =>
        {
            var w = new Watch();
            for (int i = 0; i < 20; i++)
            {
                w.Sample(-GB);
                w.Quiet(2);             // never 30 s of quiet
            }
            bool none = w.Reports.Count == 0;
            w.Quiet(1);
            return none && w.Reports.Count == 1 && w.Reports[0].Shift.NetFreeBytes == -20 * GB;
        });

        Check("detector: slow small noise is ignored", () =>
        {
            var w = new Watch();
            for (int i = 0; i < 2000; i++)
                w.Sample(-19 * MB);
            w.Quiet(5);
            return w.Reports.Count == 0;
        });

        Check("detector: below the threshold is ignored", () =>
        {
            var w = new Watch { Total = 100 * GB };
            w.Sample(0); // re-base on the new size
            w.Sample(GB - MB);
            w.Quiet(5);
            return w.Reports.Count == 0;
        });

        Check("detector: up then down netting to about zero is ignored", () =>
        {
            var w = new Watch();
            w.Sample(-20 * GB);
            w.Sample(20 * GB - 100 * MB);
            w.Quiet(5);
            return w.Reports.Count == 0;
        });

        Check("detector: an episode that never settles is reported at 30 min and starts over", () =>
        {
            var w = new Watch();
            for (int i = 0; i < 360; i++)   // an hour of steady writing
                w.Sample(-100 * MB);
            return w.Reports.Count == 2 &&
                   w.Reports[0].Ms == 10_000 + 1_800_000 &&
                   w.Reports[0].Shift.NetFreeBytes == -180 * 100 * MB &&
                   w.Reports[1].Shift.Start == w.Reports[0].Shift.End &&
                   w.Reports[1].Shift.NetFreeBytes == -180 * 100 * MB;
        });

        Check("detector: a gap over 60 s or a changed size discards the episode", () =>
        {
            var w = new Watch();
            w.Sample(-20 * GB);
            w.Sample(-20 * GB, seconds: 61);
            w.Quiet(5);
            w.Sample(-20 * GB);
            w.Total = 2000 * GB;
            w.Quiet(5);
            bool discarded = w.Reports.Count == 0;
            w.Sample(-20 * GB);
            w.Quiet(3);
            return discarded && w.Reports.Count == 1 && w.Reports[0].Shift.NetFreeBytes == -20 * GB;
        });

        Check("detector: threshold is 0.1% of the drive, between 1 GB and 5 GB", () =>
            FreeSpaceShiftDetector.ThresholdFor(64 * GB) == GB &&
            FreeSpaceShiftDetector.ThresholdFor(2000 * GB) == 2 * GB &&
            FreeSpaceShiftDetector.ThresholdFor(20_000 * GB) == 5 * GB);
    }

    // ---- sampling ----

    private static void MonitorTests()
    {
        Check("monitor: a hung drive is probed once and blocks nothing; a failed read adds no sample", () =>
        {
            long ms = 0;
            var history = new FreeSpaceHistory(() => ms);
            using var release = new ManualResetEventSlim();
            int hungReads = 0;
            string[] drives = [@"C:\", @"X:\"];
            var monitor = new FreeSpaceMonitor(history, () => drives, name =>
            {
                if (name == @"H:\")
                {
                    Interlocked.Increment(ref hungReads);
                    release.Wait();
                }
                if (name == @"X:\")
                    throw new IOException("gone");
                return new DriveSpace(100 * GB, 50 * GB);
            }, () => ms, () => DateTime.Now);

            try
            {
                bool others = monitor.Tick().Wait(5000);
                drives = [@"C:\", @"H:\", @"X:\"];
                ms += 10_000;
                Task first = monitor.Tick(); // the only one that includes the read of H:
                // C: keeps being sampled while H: hangs (a tick skips C: only while C:'s own last read is unfinished)
                others &= SpinWait.SpinUntil(() =>
                {
                    ms += 10_000;
                    return monitor.Tick().Wait(5000) && history.SampleCount(@"C:\") >= 20;
                }, 10_000);
                bool once = Volatile.Read(ref hungReads) == 1 && !first.IsCompleted &&
                            history.SampleCount(@"H:\") == 0 && history.SampleCount(@"X:\") == 0;
                release.Set();
                return others && once && first.Wait(5000) && history.SampleCount(@"H:\") == 1;
            }
            finally
            {
                release.Set();
            }
        });

        Check("monitor: reports a shift, logs one line, and creates no Dispatcher on pool threads", () =>
        {
            long ms = 0;
            long extra = 0;
            var threads = new ConcurrentBag<Thread>();
            var shifts = new ConcurrentBag<FreeSpaceShift>();
            var history = new FreeSpaceHistory(() => ms);
            string root = Path.GetPathRoot(Environment.SystemDirectory)!;
            var monitor = new FreeSpaceMonitor(history, () => [root], name =>
            {
                threads.Add(Thread.CurrentThread);
                var drive = new DriveInfo(name); // the real calls, with a made-up change added
                return new DriveSpace(drive.TotalSize, drive.TotalSize / 2 + Interlocked.Read(ref extra));
            }, () => ms, () => DateTime.Now);
            monitor.ShiftCompleted += s =>
            {
                threads.Add(Thread.CurrentThread);
                shifts.Add(s);
            };

            for (int i = 0; i < 8; i++)
            {
                if (i == 2)
                    Interlocked.Exchange(ref extra, 10 * GB);
                ms += 10_000;
                if (!monitor.Tick().Wait(5000))
                    return false;
                _ = history.TryGetTrend(root);
            }

            string log = File.ReadAllText(AppLog.Path);
            return shifts.Count == 1 && threads.Count == 9 && threads.All(t => t != Thread.CurrentThread) &&
                   threads.All(t => Dispatcher.FromThread(t) == null) &&
                   log.Split("Free space shift on").Length == 2;
        });

        Check("monitor: only fixed and removable drives are sampled", () =>
            FreeSpaceMonitor.IsSampled(DriveType.Fixed) && FreeSpaceMonitor.IsSampled(DriveType.Removable) &&
            !FreeSpaceMonitor.IsSampled(DriveType.Network) && !FreeSpaceMonitor.IsSampled(DriveType.CDRom));
    }

    // ---- wording ----

    private static DriveTrend Trend(long? shortDelta, double shortMinutes, long? longDelta = null, double longMinutes = 60) => new(
        shortDelta is { } s ? new SpaceChange(s, TimeSpan.FromMinutes(shortMinutes)) : null,
        longDelta is { } l ? new SpaceChange(l, TimeSpan.FromMinutes(longMinutes)) : null,
        []);

    private static string Row(DriveTrend? trend)
    {
        var row = new DriveTrendViewModel();
        row.Update(trend);
        return row.Text;
    }

    private static FreeSpaceShift Shift(string drive, long netFree, long free = 446 * GB) =>
        new(drive, netFree, new DateTime(2030, 1, 1, 14, 31, 5), new DateTime(2030, 1, 1, 14, 34, 40), free);

    private static void TextTests()
    {
        Check("trend text: signs, colours, no change, short history, collecting", () =>
        {
            long used = (long)(1.2 * GB), freed = -340 * MB;
            var row = new DriveTrendViewModel();
            row.Update(Trend(used, 5, freed, 60));
            return row.Text == "5 min  +1.20 GB   •   1 h  −340 MB" &&
                   row.FirstBrush == UsageBrushes.TrendUsed && row.SecondBrush == UsageBrushes.TrendFreed &&
                   Row(Trend(MB - 1, 5, -(MB - 1), 60)) == "5 min  no change   •   1 h  no change" &&
                   Row(Trend(MB, 5, MB, 12)) == "5 min  +1.00 MB   •   12 min  +1.00 MB" &&
                   Row(Trend(GB, 4, GB, 4)) == "4 min  +1.00 GB" &&
                   Row(Trend(GB, 40.0 / 60, GB, 40.0 / 60)) == "40 s  +1.00 GB" &&
                   Row(Trend(null, 0)) == "Trend: collecting…" && Row(null) == "Trend: collecting…";
        });

        Check("compact sizes", () =>
            TrendText.Compact((long)(12.4 * GB)) == "12.4 GB" && TrendText.Compact(446 * GB) == "446 GB" &&
            TrendText.Compact(-340 * MB) == "340 MB" && TrendText.Compact(0) == "0 B" &&
            TrendText.Compact(1024 * MB - 1) == "1.00 GB");

        Check("notice text: one drive", () =>
        {
            NoticeContent freed = TrendText.Notice([Shift(@"C:\", (long)(12.4 * GB))], EnUs);
            NoticeContent used = TrendText.Notice([Shift(@"C:\", -(long)(12.4 * GB))], EnUs);
            return freed.Lines.Count == 1 && freed.Lines[0].Text == "C:  12.4 GB freed" && freed.Lines[0].Kind == ChangeKind.Freed &&
                   Plain(freed.Detail) == "2:31 – 2:34 PM  •  446 GB free" &&
                   used.Lines[0].Text == "C:  12.4 GB used" && used.Lines[0].Kind == ChangeKind.Used;
        });

        Check("notice times: same minute, across noon, 24 hour culture", () =>
        {
            var a = new DateTime(2030, 1, 1, 11, 59, 0);
            var b = new DateTime(2030, 1, 1, 12, 1, 0);
            return Plain(TrendText.TimeRange(a, a.AddSeconds(30), EnUs)) == "11:59 AM" &&
                   Plain(TrendText.TimeRange(a, b, EnUs)) == "11:59 AM – 12:01 PM" &&
                   TrendText.TimeRange(a, b, CultureInfo.GetCultureInfo("de-DE")) == "11:59 – 12:01";
        });

        Check("notice text: two drives, largest first", () =>
        {
            NoticeContent n = TrendText.Notice([Shift(@"D:\", 2 * GB), Shift(@"C:\", -9 * GB)], EnUs);
            return n.Detail == null && n.Lines.Select(l => l.Text).SequenceEqual(["C:  9.00 GB used", "D:  2.00 GB freed"]);
        });

        Check("notice text: three drives fit two lines", () =>
        {
            NoticeContent n = TrendText.Notice([Shift(@"D:\", 2 * GB), Shift(@"C:\", -9 * GB), Shift(@"E:\", 3 * GB)], EnUs);
            return n.Detail == null &&
                   n.Lines.Select(l => l.Text).SequenceEqual(["C:  9.00 GB used", "E:  3.00 GB freed  +1 more"]);
        });
    }

    /// <summary>Newer ICU data puts a narrow no-break space before AM/PM.</summary>
    private static string Plain(string? text) => (text ?? "").Replace('\u202F', ' ');

    // ---- notice window handling ----

    private static void NotifierTests()
    {
        Check("notifier: combines shifts, updates while visible, reuses one window", () =>
        {
            var made = new List<FakeNotice>();
            using var n = new FreeSpaceNotifier(() => { made.Add(new FakeNotice()); return made[^1]; }, () => null);
            n.Add(Shift(@"C:\", 2 * GB));
            n.Add(Shift(@"D:\", 3 * GB));
            bool waiting = made.Count == 0;
            n.ShowPending();
            bool combined = made.Count == 1 && made[0].Presented.Count == 1 && made[0].Presented[0].Lines.Count == 2;
            n.Add(Shift(@"E:\", 4 * GB));
            bool updated = made[0].Presented.Count == 2 && made[0].Presented[1].Lines[1].Suffix == "  +1 more";
            n.Dismiss();
            n.Add(Shift(@"C:\", -5 * GB));
            n.ShowPending();
            return waiting && combined && updated && made.Count == 1 && made[0].Dismisses == 1 &&
                   made[0].Presented[2].Lines.Count == 1;
        });

        Check("notifier: suppressed notices are skipped with the reason logged", () =>
        {
            string? reason = "presentation mode is on";
            var window = new FakeNotice();
            int made = 0;
            using var n = new FreeSpaceNotifier(() => { made++; return window; }, () => reason);
            n.Add(Shift(@"C:\", 2 * GB));
            n.ShowPending();
            bool skipped = made == 0 && File.ReadAllText(AppLog.Path).Contains("skipped: presentation mode is on");
            reason = null;
            n.ShowPending(); // the skipped one is not kept
            return skipped && made == 0;
        });

        Check("notifier: a failing window is logged, closed and replaced next time", () =>
        {
            var made = new List<FakeNotice>();
            using var n = new FreeSpaceNotifier(
                () => { made.Add(new FakeNotice { ThrowOnPresent = made.Count == 0 }); return made[^1]; }, () => null);
            n.Add(Shift(@"C:\", 2 * GB));
            n.ShowPending();
            bool discarded = made[0].Closes == 1 && File.ReadAllText(AppLog.Path).Contains("Free space notice failed");
            n.Add(Shift(@"C:\", 2 * GB));
            n.ShowPending();
            return discarded && made.Count == 2 && made[1].Presented.Count == 1;
        });

        Check("notifier: its timers show after the combine delay and hide after the visible time", () =>
        {
            var window = new FakeNotice();
            using var n = new FreeSpaceNotifier(() => window, () => null);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            n.Add(Shift(@"C:\", 2 * GB));
            Pump(() => window.Presented.Count == 1, 5000);
            double shown = clock.Elapsed.TotalSeconds;
            Pump(() => window.Dismisses == 1, 8000);
            double hidden = clock.Elapsed.TotalSeconds;
            return window.Presented.Count == 1 && window.Dismisses == 1 && shown >= 1.9 && hidden - shown >= 3.9;
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    private static void WindowTests()
    {
        // The handle is created without showing the window
        Check("notice window: no focus, not in Alt+Tab, click-through, never shown by being made", () =>
        {
            var window = new FreeSpaceNoticeWindow();
            IntPtr handle = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            int style = GetWindowLong(handle, -20); // GWL_EXSTYLE
            const int noActivate = 0x08000000, toolWindow = 0x80, transparent = 0x20;
            bool ok = (style & noActivate) != 0 && (style & toolWindow) != 0 && (style & transparent) != 0 &&
                      !window.IsVisible && !window.ShowActivated && !window.ShowInTaskbar && window.Topmost;
            window.Close();
            return ok;
        });
    }

    private static void Pump(Func<bool> until, int timeoutMs)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!until() && clock.ElapsedMilliseconds < timeoutMs)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    // ---- rendering to PNG ----

    private static void Render(string dir)
    {
        Directory.CreateDirectory(dir);

        long ms = 10_000_000;
        var history = new FreeSpaceHistory(() => ms);
        const long total = 931 * GB;
        // C: an hour with a few steps; D: twelve minutes; E: nothing yet; Z: a network drive
        long start = ms;
        for (int i = 0; i <= 360; i++)
        {
            ms = start + i * 10_000L;
            long used = 480 * GB + i * 2 * MB + (i > 100 ? 6 * GB : 0) - (i > 250 ? 9 * GB : 0) + (i > 340 ? (i - 340) * 60 * MB : 0);
            history.Add(@"C:\", total, total - used);
            if (i >= 288)
                history.Add(@"D:\", 1863 * GB, 700 * GB + (i - 288) * 5 * MB);
        }

        DriveItemViewModel Drive(string name, string label, long size, long free, bool sampled = true) =>
            new(new DriveInfo(name), (label, "NTFS", size, free, sampled));

        var popup = new TrayHoverWindow(history);
        popup.ShowSample(
            [
                Drive(@"C:\", "Windows", total, 446 * GB),
                Drive(@"D:\", "Data", 1863 * GB, 701 * GB),
                Drive(@"E:\", "USB stick", 58 * GB, 3 * GB),
                Drive(@"Z:\", "Share", 4000 * GB, 1500 * GB, sampled: false),
            ],
            new MemoryStatusViewModel(64 * GB, 38 * GB, 22 * GB, 31 * GB, 72 * GB, 44 * GB),
            [new PageFileViewModel(@"C:\pagefile.sys", 512, 2048, 8192)]);
        SavePng((FrameworkElement)popup.Content, 370, Path.Combine(dir, "popup.png"));

        var one = new FreeSpaceNoticeWindow();
        one.SetContent(TrendText.Notice([Shift(@"C:\", (long)(12.4 * GB))], EnUs));
        SavePng((FrameworkElement)one.Content, double.PositiveInfinity, Path.Combine(dir, "notice-1.png"));

        var two = new FreeSpaceNoticeWindow();
        two.SetContent(TrendText.Notice(
            [Shift(@"C:\", -(long)(12.4 * GB)), Shift(@"D:\", 3 * GB), Shift(@"E:\", 2 * GB)], EnUs));
        SavePng((FrameworkElement)two.Content, double.PositiveInfinity, Path.Combine(dir, "notice-2.png"));
    }

    private static void SavePng(FrameworkElement element, double width, string path)
    {
        void Layout()
        {
            element.Measure(new System.Windows.Size(width, double.PositiveInfinity));
            element.Arrange(new Rect(element.DesiredSize));
            element.UpdateLayout();
            element.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); // let bindings finish
        }
        Layout();
        Layout();

        const double scale = 2;
        var size = element.RenderSize;
        var backdrop = new DrawingVisual();
        using (DrawingContext dc = backdrop.RenderOpen())
            dc.DrawRectangle(new SolidColorBrush(System.Windows.Media.Color.FromRgb(70, 90, 110)), null, new Rect(size));
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * scale), (int)Math.Ceiling(size.Height * scale),
            96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(backdrop);
        bitmap.Render(element);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(path))
            encoder.Save(file);
        Console.WriteLine($"{path}  ({size.Width:0} x {size.Height:0} DIP)");
    }

    private static void Check(string name, Func<bool> test)
    {
        bool ok;
        try { ok = test(); }
        catch (Exception ex) { Console.WriteLine($"      exception: {ex}"); ok = false; }
        Console.WriteLine($"{(ok ? "PASS" : "FAIL")}: {name}");
        if (!ok) _failures++;
    }
}
