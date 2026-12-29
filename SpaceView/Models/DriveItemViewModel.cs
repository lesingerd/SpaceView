using System.IO;
using SpaceView.Core;

namespace SpaceView.Models;

public sealed class DriveItemViewModel
{
    public DriveInfo DriveInfo { get; }
    public string Name { get; }
    public string VolumeLabel { get; }
    public string DriveFormat { get; }
    public long TotalSize { get; }
    public long FreeSpace { get; }
    public long UsedSpace { get; }
    public double UsedPercentage { get; }
    public double FreePercentage { get; }

    public string DisplayTitle { get; }
    public string UsageSummary { get; }
    public string TrayFreeSummary { get; }
    public string UsedVsTotalText { get; }
    public System.Windows.Media.SolidColorBrush BarBrush => UsageBrushes.ForDriveUsage(UsedPercentage);

    /// <summary>Fixed and removable drives have their free space sampled, and so a trend row in the tray popup.</summary>
    public bool IsTrendSampled { get; }
    /// <summary>The popup's trend row for this drive (set by the popup, on the UI thread; null: no row).</summary>
    public DriveTrendViewModel? Trend { get; set; }
    public System.Windows.Visibility TrendVisibility =>
        Trend == null ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;

    public DriveItemViewModel(DriveInfo drive)
        : this(drive, ReadFacts(drive))
    {
    }

    private static (string Label, string Format, long Total, long Free, bool Sampled) ReadFacts(DriveInfo drive)
    {
        string label = "Local Disk";
        string format = "Unknown";
        long total = 0;
        long free = 0;
        bool sampled = false;

        try
        {
            if (!string.IsNullOrWhiteSpace(drive.VolumeLabel))
                label = drive.VolumeLabel;
            format = drive.DriveFormat;
            total = drive.TotalSize;
            free = drive.AvailableFreeSpace;
            sampled = FreeSpaceMonitor.IsSampled(drive.DriveType);
        }
        catch
        {
            // Ignore partial drive metadata failures
        }

        return (label, format, total, free, sampled);
    }

    /// <summary>From figures already read (also how tests make up drives).</summary>
    internal DriveItemViewModel(DriveInfo drive, (string Label, string Format, long Total, long Free, bool Sampled) facts)
    {
        DriveInfo = drive;
        Name = drive.Name;
        var (label, format, total, free, sampled) = facts;
        IsTrendSampled = sampled;

        VolumeLabel = label;
        DriveFormat = format;
        TotalSize = Math.Max(1, total);
        FreeSpace = Math.Clamp(free, 0, TotalSize);
        UsedSpace = Math.Max(0, TotalSize - FreeSpace);

        UsedPercentage = total > 0 ? Math.Clamp((double)UsedSpace / TotalSize * 100.0, 0.0, 100.0) : 0.0;
        FreePercentage = total > 0 ? Math.Clamp((double)FreeSpace / TotalSize * 100.0, 0.0, 100.0) : 0.0;

        DisplayTitle = $"{Name.TrimEnd('\\')}  [{VolumeLabel}]  •  {DriveFormat}";
        UsageSummary = $"{SizeFormatter.FormatBytes(UsedSpace)} used of {SizeFormatter.FormatBytes(TotalSize)} ({SizeFormatter.FormatBytes(FreeSpace)} free)";
        TrayFreeSummary = $"{SizeFormatter.FormatBytes(FreeSpace)} free ({FreePercentage:0.0}%)";
        UsedVsTotalText = $"{UsedPercentage:0.0}% used  •  {SizeFormatter.FormatBytes(FreeSpace)} / {SizeFormatter.FormatBytes(TotalSize)} free";
    }

    /// <summary>How long one enumeration waits for the drives to answer before reporting the slow ones as unresponsive.</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    private static readonly object EnumerationLock = new();
    private static Task<DriveEnumeration>? _enumeration;      // the one enumeration in flight (null or completed: none)
    private static readonly Dictionary<string, Task<DriveItemViewModel?>> Probes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, DriveItemViewModel> LastGoodByName = new(StringComparer.OrdinalIgnoreCase);
    private static volatile DriveEnumeration _lastResult = new(new List<DriveItemViewModel>(), new List<string>());

    /// <summary>The result of the most recent enumeration that finished (empty before the first one), for callers that must not wait.</summary>
    public static DriveEnumeration LastResult => _lastResult;

    /// <summary>
    /// Lists the ready drives without ever blocking the caller on a drive that does not answer (a sleeping disk, a dead
    /// network share, an optical drive spinning up). Each drive is probed on its own background task, and only one
    /// enumeration runs at a time: callers that arrive meanwhile share it. A drive that has not answered within the
    /// timeout is reported in <see cref="DriveEnumeration.Unresponsive"/> (with its last known details if there are any, so
    /// it does not drop out of a list); its probe is not repeated until it returns, so a hung drive never piles up tasks.
    /// </summary>
    public static Task<DriveEnumeration> GetReadyDrivesAsync()
    {
        lock (EnumerationLock)
        {
            if (_enumeration == null || _enumeration.IsCompleted)
                _enumeration = Task.Run(EnumerateDrivesAsync);
            return _enumeration;
        }
    }

    private static async Task<DriveEnumeration> EnumerateDrivesAsync()
    {
        var probes = new List<(string Name, Task<DriveItemViewModel?> Probe)>();
        try
        {
            DriveInfo[] drives = DriveInfo.GetDrives();
            lock (EnumerationLock)
            {
                foreach (DriveInfo d in drives)
                {
                    // A probe still running from an earlier enumeration (a hung drive) is waited on again, not restarted
                    if (!Probes.TryGetValue(d.Name, out Task<DriveItemViewModel?>? probe) || probe.IsCompleted)
                    {
                        DriveInfo drive = d;
                        probe = Task.Run(() => ProbeDrive(drive));
                        Probes[d.Name] = probe;
                    }
                    probes.Add((d.Name, probe));
                }
            }
        }
        catch
        {
            // Ignore enumeration errors
        }

        Task all = Task.WhenAll(probes.Select(p => p.Probe));
        await Task.WhenAny(all, Task.Delay(ProbeTimeout)).ConfigureAwait(false);

        var ready = new List<DriveItemViewModel>();
        var unresponsive = new List<string>();
        lock (EnumerationLock)
        {
            foreach ((string name, Task<DriveItemViewModel?> probe) in probes)
            {
                if (probe.IsCompletedSuccessfully)
                {
                    if (probe.Result is { } item)
                    {
                        ready.Add(item);
                        LastGoodByName[name] = item;
                    }
                    else
                    {
                        LastGoodByName.Remove(name); // not ready (no media) or unreadable
                    }
                }
                else if (!probe.IsCompleted)
                {
                    unresponsive.Add(name);
                    if (LastGoodByName.TryGetValue(name, out DriveItemViewModel? lastGood))
                        ready.Add(lastGood);
                }
            }
        }

        var result = new DriveEnumeration(ready, unresponsive);
        _lastResult = result;
        return result;
    }

    private static DriveItemViewModel? ProbeDrive(DriveInfo drive)
    {
        try
        {
            return drive.IsReady ? new DriveItemViewModel(drive) : null;
        }
        catch
        {
            return null;
        }
    }
}

public sealed class DriveEnumeration
{
    /// <summary>Drives that are ready, plus the last known details of drives that did not answer in time.</summary>
    public IReadOnlyList<DriveItemViewModel> Drives { get; }
    /// <summary>Names of drives that did not answer in time.</summary>
    public IReadOnlyList<string> Unresponsive { get; }

    public DriveEnumeration(IReadOnlyList<DriveItemViewModel> drives, IReadOnlyList<string> unresponsive)
    {
        Drives = drives;
        Unresponsive = unresponsive;
    }
}
