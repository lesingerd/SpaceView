namespace SpaceView.Core;

/// <summary>The change in used space (positive = more used) and the time it actually covers.</summary>
public readonly record struct SpaceChange(long UsedDelta, TimeSpan Span);

/// <summary>One point of the used space graph: how long ago it was sampled, and the used bytes then.</summary>
public readonly record struct UsedPoint(long AgeMs, long UsedBytes);

/// <summary>What is known about one drive: the changes over the two windows (null: too little history) and the graph.</summary>
public sealed record DriveTrend(SpaceChange? Short, SpaceChange? Long, UsedPoint[] Points);

/// <summary>
/// The free space of each drive over the last hour or so, in a fixed ring buffer per drive. Plain numbers only (it is fed
/// from pool threads, where no WPF object may be created). Thread-safe.
/// </summary>
internal sealed class FreeSpaceHistory
{
    /// <summary>Just over an hour at one sample every 10 seconds.</summary>
    public const int Capacity = 380;

    public static readonly TimeSpan ShortWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LongWindow = TimeSpan.FromHours(1);

    private const long MinSpanMs = 30_000;    // less history than this: no figure
    private const long MaxGapMs = 60_000;     // a sample this much older than a window start is not "just before" it
    private const long ForgetMs = 3_600_000;  // a drive without a sample for this long is dropped

    /// <summary>The application's history. The clock includes time spent asleep.</summary>
    public static FreeSpaceHistory Shared { get; } = new(() => Environment.TickCount64);

    private sealed class Ring
    {
        public readonly (long Ms, long Free)[] Items = new (long, long)[Capacity];
        public int Start;
        public int Count;
        public long Total;

        /// <summary>The i-th sample, 0 = oldest.</summary>
        public (long Ms, long Free) this[int i] => Items[(Start + i) % Capacity];

        public void Add(long ms, long free)
        {
            Items[(Start + Count) % Capacity] = (ms, free);
            if (Count < Capacity)
                Count++;
            else
                Start = (Start + 1) % Capacity;
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Ring> _drives = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<long> _clock;

    public FreeSpaceHistory(Func<long> clock) => _clock = clock;

    public int DriveCount
    {
        get { lock (_gate) return _drives.Count; }
    }

    public int SampleCount(string drive)
    {
        lock (_gate)
            return _drives.TryGetValue(drive, out Ring? ring) ? ring.Count : 0;
    }

    public void Add(string drive, long totalBytes, long freeBytes)
    {
        lock (_gate)
        {
            if (!_drives.TryGetValue(drive, out Ring? ring) || ring.Total != totalBytes) // another disk under this letter
                _drives[drive] = ring = new Ring { Total = totalBytes };
            ring.Add(_clock(), freeBytes);
        }
    }

    /// <summary>Drops the drives that have had no sample for over an hour.</summary>
    public void Prune()
    {
        lock (_gate)
        {
            long now = _clock();
            foreach (string name in _drives.Where(d => now - d.Value[d.Value.Count - 1].Ms > ForgetMs).Select(d => d.Key).ToList())
                _drives.Remove(name);
        }
    }

    /// <summary>Null when nothing has been sampled for the drive.</summary>
    public DriveTrend? TryGetTrend(string drive)
    {
        lock (_gate)
        {
            if (!_drives.TryGetValue(drive, out Ring? ring))
                return null;

            long now = _clock();
            long hour = (long)LongWindow.TotalMilliseconds;
            var points = new List<UsedPoint>(ring.Count);
            for (int i = 0; i < ring.Count; i++)
            {
                var (ms, free) = ring[i];
                if (now - ms <= hour)
                    points.Add(new UsedPoint(now - ms, ring.Total - free));
            }

            // A drive that has stopped answering has no current figure to report
            bool stale = now - ring[ring.Count - 1].Ms > MaxGapMs;
            return new DriveTrend(
                stale ? null : Change(ring, ShortWindow),
                stale ? null : Change(ring, LongWindow),
                points.ToArray());
        }
    }

    /// <summary>
    /// The newest sample against the one at or just before the window start. With less history than the window (or a gap,
    /// such as sleep, across its start) the oldest sample inside the window is used, and the span says how far back it is.
    /// </summary>
    private static SpaceChange? Change(Ring ring, TimeSpan window)
    {
        var newest = ring[ring.Count - 1];
        long start = newest.Ms - (long)window.TotalMilliseconds;

        int i = ring.Count - 1;
        while (i > 0 && ring[i].Ms > start)
            i--;
        if (ring[i].Ms < start - MaxGapMs && i < ring.Count - 1)
            i++;

        var baseline = ring[i];
        long span = newest.Ms - baseline.Ms;
        if (span < MinSpanMs)
            return null;
        return new SpaceChange(baseline.Free - newest.Free, TimeSpan.FromMilliseconds(span));
    }
}
