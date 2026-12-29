namespace SpaceView.Core;

/// <summary>A large change in a drive's free space that has settled down.</summary>
/// <param name="NetFreeBytes">Positive: space was freed. Negative: space was used.</param>
/// <param name="Start">Wall clock just before the first change.</param>
/// <param name="End">Wall clock of the last sample that still changed.</param>
internal sealed record FreeSpaceShift(string Drive, long NetFreeBytes, DateTime Start, DateTime End, long FreeBytes);

/// <summary>
/// Watches one drive's samples for a large shift in free space. A sample that differs enough from the previous one opens an
/// "episode"; once things have been quiet for a while the net change since before it is reported, if large enough.
/// Pure logic: no timers, no I/O. Not thread-safe (one probe per drive feeds it).
/// </summary>
internal sealed class FreeSpaceShiftDetector
{
    // ---- experiment with these ----

    /// <summary>A sample is "active" when free space changed at least this much since the previous one.</summary>
    public const long ActiveBytes = 20L * 1024 * 1024;
    /// <summary>The episode has settled once this long passes with no active sample.</summary>
    public const long QuietMs = 30_000;
    /// <summary>An episode that never settles is reported after this long, and a new one starts.</summary>
    public const long MaxEpisodeMs = 30 * 60_000;
    /// <summary>A longer pause between samples (sleep, a hung drive) discards the episode.</summary>
    public const long MaxGapMs = 60_000;
    /// <summary>The reporting threshold is this fraction of the drive's size...</summary>
    public const double ThresholdFraction = 0.001;
    /// <summary>...but at least this...</summary>
    public const long MinThresholdBytes = 1L << 30;
    /// <summary>...and at most this.</summary>
    public const long MaxThresholdBytes = 5L << 30;

    // -------------------------------

    private readonly string _drive;

    private bool _hasPrevious;
    private long _previousMs, _previousFree, _total;
    private DateTime _previousWall;

    private bool _inEpisode;
    private long _baselineFree, _startMs, _lastActiveMs;
    private DateTime _startWall, _lastActiveWall;

    public FreeSpaceShiftDetector(string drive) => _drive = drive;

    public static long ThresholdFor(long totalBytes) =>
        Math.Clamp((long)(totalBytes * ThresholdFraction), MinThresholdBytes, MaxThresholdBytes);

    /// <summary>Feeds one sample; returns the shift it completes, if any.</summary>
    public FreeSpaceShift? Add(long ms, DateTime wall, long totalBytes, long freeBytes)
    {
        FreeSpaceShift? shift = null;

        if (!_hasPrevious || totalBytes != _total || ms - _previousMs > MaxGapMs)
        {
            _inEpisode = false; // re-base
        }
        else
        {
            bool active = Math.Abs(freeBytes - _previousFree) >= ActiveBytes;
            if (active)
            {
                if (!_inEpisode)
                {
                    _inEpisode = true;
                    _baselineFree = _previousFree;
                    _startWall = _previousWall;
                    _startMs = _previousMs;
                }
                _lastActiveMs = ms;
                _lastActiveWall = wall;
            }

            if (_inEpisode)
            {
                if (ms - _lastActiveMs >= QuietMs)
                {
                    shift = Report(totalBytes, freeBytes);
                    _inEpisode = false;
                }
                else if (ms - _startMs >= MaxEpisodeMs)
                {
                    shift = Report(totalBytes, freeBytes);
                    _baselineFree = freeBytes;
                    _startWall = _lastActiveWall = wall;
                    _startMs = _lastActiveMs = ms;
                }
            }
        }

        _hasPrevious = true;
        _previousMs = ms;
        _previousWall = wall;
        _previousFree = freeBytes;
        _total = totalBytes;
        return shift;
    }

    private FreeSpaceShift? Report(long totalBytes, long freeBytes)
    {
        long net = freeBytes - _baselineFree;
        return Math.Abs(net) >= ThresholdFor(totalBytes)
            ? new FreeSpaceShift(_drive, net, _startWall, _lastActiveWall, freeBytes)
            : null;
    }
}
