using System.IO;

namespace SpaceView.Core;

/// <summary>The size of a drive and how much of it is free.</summary>
internal readonly record struct DriveSpace(long TotalBytes, long FreeBytes);

/// <summary>
/// Samples the free space of the fixed and removable drives every 10 seconds into a <see cref="FreeSpaceHistory"/> and a
/// <see cref="FreeSpaceShiftDetector"/> per drive. Each drive is read by its own pool task, which is not repeated while an
/// earlier one is still running, so a hung drive neither blocks the others nor piles up tasks. Plain numbers only: nothing
/// here may create a WPF object.
/// </summary>
internal sealed class FreeSpaceMonitor
{
    public static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(10);

    public static FreeSpaceMonitor Shared { get; } =
        new(FreeSpaceHistory.Shared, ListLocalDrives, ReadSpace, () => Environment.TickCount64, () => DateTime.Now);

    private sealed class DriveState
    {
        public required FreeSpaceShiftDetector Detector;
        public Task Probe = Task.CompletedTask;
        public long LastSeenMs;
    }

    private readonly FreeSpaceHistory _history;
    private readonly Func<IEnumerable<string>> _listDrives;
    private readonly Func<string, DriveSpace?> _readDrive;
    private readonly Func<long> _clock;
    private readonly Func<DateTime> _wallClock;

    private readonly object _gate = new();
    private readonly Dictionary<string, DriveState> _drives = new(StringComparer.OrdinalIgnoreCase);
    private System.Threading.Timer? _timer;
    private volatile bool _stopped;

    /// <summary>Raised on a pool thread when a large shift in free space has settled.</summary>
    public event Action<FreeSpaceShift>? ShiftCompleted;

    public FreeSpaceMonitor(FreeSpaceHistory history, Func<IEnumerable<string>> listDrives,
        Func<string, DriveSpace?> readDrive, Func<long> clock, Func<DateTime> wallClock)
    {
        _history = history;
        _listDrives = listDrives;
        _readDrive = readDrive;
        _clock = clock;
        _wallClock = wallClock;
    }

    /// <summary>Takes a first sample now, then one every <see cref="SampleInterval"/>.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_timer != null || _stopped)
                return;
            _timer = new System.Threading.Timer(_ => OnTimer(), null, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    private void OnTimer()
    {
        try
        {
            _ = Tick(); // never waits for the drives
        }
        catch (Exception ex)
        {
            AppLog.Error("Free space sampling failed", ex);
        }
        finally
        {
            lock (_gate)
                _timer?.Change(SampleInterval, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Starts a read of every drive that has none running; the task completes when those reads have (for tests).</summary>
    internal Task Tick()
    {
        var started = new List<Task>();
        _history.Prune();

        List<string> names = _listDrives().ToList();
        lock (_gate)
        {
            long now = _clock();
            foreach (string name in names)
            {
                if (!_drives.TryGetValue(name, out DriveState? state))
                    _drives[name] = state = new DriveState { Detector = new FreeSpaceShiftDetector(name) };
                state.LastSeenMs = now;

                if (!state.Probe.IsCompleted)
                    continue;

                DriveState drive = state;
                string driveName = name;
                state.Probe = Task.Run(() => Sample(driveName, drive.Detector));
                started.Add(state.Probe);
            }

            foreach (string gone in _drives.Where(d => d.Value.Probe.IsCompleted && now - d.Value.LastSeenMs > 3_600_000)
                                           .Select(d => d.Key).ToList())
                _drives.Remove(gone);
        }

        return Task.WhenAll(started);
    }

    /// <summary>Runs on a pool thread; only one at a time per drive, so the detector needs no lock.</summary>
    private void Sample(string name, FreeSpaceShiftDetector detector)
    {
        try
        {
            if (_readDrive(name) is not { } space || _stopped)
                return; // a failed read adds no sample

            _history.Add(name, space.TotalBytes, space.FreeBytes);
            if (detector.Add(_clock(), _wallClock(), space.TotalBytes, space.FreeBytes) is not { } shift)
                return;

            AppLog.Info($"Free space shift on {shift.Drive} {TrendText.Compact(shift.NetFreeBytes)} " +
                        $"{(shift.NetFreeBytes > 0 ? "freed" : "used")} between {shift.Start:HH:mm:ss} and {shift.End:HH:mm:ss}; " +
                        $"{TrendText.Compact(shift.FreeBytes)} free");
            ShiftCompleted?.Invoke(shift);
        }
        catch (IOException)
        {
            // The media went away between the check and the read
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error($"Free space sampling of {name} failed", ex);
        }
    }

    /// <summary>Fixed and removable drives only: network and optical drives are never polled.</summary>
    private static IEnumerable<string> ListLocalDrives() =>
        DriveInfo.GetDrives().Where(d => IsSampled(d.DriveType)).Select(d => d.Name);

    public static bool IsSampled(DriveType type) => type is DriveType.Fixed or DriveType.Removable;

    private static DriveSpace? ReadSpace(string name)
    {
        var drive = new DriveInfo(name);
        return drive.IsReady ? new DriveSpace(drive.TotalSize, drive.AvailableFreeSpace) : null;
    }
}
