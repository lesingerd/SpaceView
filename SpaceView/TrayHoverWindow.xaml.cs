using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SpaceView.Core;
using SpaceView.Models;
using SpaceView.Native;

namespace SpaceView;

public partial class TrayHoverWindow : Window, IHoverPopup
{
    public TrayHoverWindow()
        : this(FreeSpaceHistory.Shared)
    {
    }

    /// <summary>Lets tests supply the history.</summary>
    internal TrayHoverWindow(FreeSpaceHistory history)
    {
        _history = history;
        InitializeComponent();

        _memoryTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _memoryTimer.Tick += (_, _) => ShowMemory();
        _trendTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TrendRefreshInterval };
        _trendTimer.Tick += (_, _) => RefreshTrends();
        // Nothing runs while the popup is closed
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue)
            {
                _memoryTimer.Start();
                _trendTimer.Start();
            }
            else
            {
                _memoryTimer.Stop();
                _trendTimer.Stop();
                _trendsReadAt = null; // read afresh at the next opening
            }
        };
    }

    private readonly DispatcherTimer _memoryTimer;

    private static readonly TimeSpan TrendRefreshInterval = TimeSpan.FromSeconds(10);
    private readonly DispatcherTimer _trendTimer;
    private readonly FreeSpaceHistory _history;
    // One row per drive letter, kept for the life of the popup and updated in place
    private readonly Dictionary<string, DriveTrendViewModel> _trends = new(StringComparer.OrdinalIgnoreCase);
    private long? _trendsReadAt;

    /// <summary>Gives each sampled drive its trend row, then binds the list.</summary>
    private void ShowDrives(IReadOnlyList<DriveItemViewModel> drives)
    {
        foreach (DriveItemViewModel drive in drives)
        {
            if (!drive.IsTrendSampled)
            {
                drive.Trend = null;
                continue;
            }

            if (!_trends.TryGetValue(drive.Name, out DriveTrendViewModel? row))
            {
                _trends[drive.Name] = row = new DriveTrendViewModel();
                row.Update(_history.TryGetTrend(drive.Name));
            }
            drive.Trend = row;
        }

        DrivesItemsControl.ItemsSource = drives;
    }

    /// <summary>Updates the trend rows, at most every 10 seconds while the popup stays open.</summary>
    private void RefreshTrends()
    {
        long now = Environment.TickCount64;
        if (_trendsReadAt is { } last && now - last < TrendRefreshInterval.TotalMilliseconds - 500)
            return;
        _trendsReadAt = now;

        try
        {
            foreach (var (name, row) in _trends)
                row.Update(_history.TryGetTrend(name));
        }
        catch (Exception ex)
        {
            AppLog.Error("Updating the drive trends failed", ex);
        }
    }

    /// <summary>Fills the popup with the given figures without reading anything from the system (for rendering tests).</summary>
    internal void ShowSample(IReadOnlyList<DriveItemViewModel> drives, MemoryStatusViewModel memory, IReadOnlyList<PageFileViewModel> pageFiles)
    {
        ShowDrives(drives);
        ShowMemory(memory);
        ShowPageFiles(pageFiles);
    }

    /// <summary>Reads the memory figures (a call of microseconds) and rebinds the section; hides it when the read fails.</summary>
    private void ShowMemory() => ShowMemory(MemoryStatusViewModel.TryRead());

    private void ShowMemory(MemoryStatusViewModel? status)
    {
        if (status == null)
        {
            MemorySection.Visibility = Visibility.Collapsed;
            return;
        }

        MemorySection.DataContext = status;
        MemorySection.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Shows the last known drive list at once and positions the window; the list is then refreshed in the background
    /// (a drive that hangs must not freeze the tray) and the window is positioned again if it changed.
    /// </summary>
    public void RefreshAndPositionNearCursor()
    {
        RefreshTrends();
        ShowDrives(DriveItemViewModel.LastResult.Drives);
        ShowPageFiles(PageFileViewModel.LastResult);
        ShowMemory();
        PositionNearCursor();
        _ = RefreshDrivesAsync();
    }

    /// <summary>Shows the page files cached by the background refresh (the popup never queries); hides the section when there are none.</summary>
    private void ShowPageFiles(IReadOnlyList<PageFileViewModel> pageFiles)
    {
        if (!ReferenceEquals(PageFilesItemsControl.ItemsSource, pageFiles))
            PageFilesItemsControl.ItemsSource = pageFiles;
        PageFileSection.Visibility = pageFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RefreshDrivesAsync()
    {
        try
        {
            DriveEnumeration result = await DriveItemViewModel.GetReadyDrivesAsync();
            if (!IsVisible)
                return;

            ShowDrives(result.Drives);
            PositionNearCursor();
        }
        catch
        {
            // Keep showing the previous list
        }
    }

    private void PositionNearCursor()
    {
        UpdateLayout();

        NtfsNative.GetCursorPos(out var pt);
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y));
        var workArea = screen.WorkingArea;

        double dpiX = 1.0;
        double dpiY = 1.0;
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            dpiX = source.CompositionTarget.TransformToDevice.M11;
            dpiY = source.CompositionTarget.TransformToDevice.M22;
        }
        else
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            dpiX = dpi.DpiScaleX;
            dpiY = dpi.DpiScaleY;
        }

        double cursorDipX = pt.X / dpiX;
        double cursorDipY = pt.Y / dpiY;

        double workLeft = workArea.Left / dpiX;
        double workTop = workArea.Top / dpiY;
        double workRight = workArea.Right / dpiX;
        double workBottom = workArea.Bottom / dpiY;

        double winWidth = ActualWidth > 0 ? ActualWidth : Width;
        double winHeight = ActualHeight > 0 ? ActualHeight : 220;

        double targetLeft = cursorDipX - (winWidth / 2);
        double targetTop = cursorDipY - winHeight - 12;

        // Clamp within screen working area
        if (targetLeft + winWidth > workRight - 6)
            targetLeft = workRight - winWidth - 6;
        if (targetLeft < workLeft + 6)
            targetLeft = workLeft + 6;

        if (targetTop < workTop + 6)
            targetTop = cursorDipY + 16;
        if (targetTop + winHeight > workBottom - 4)
            targetTop = workBottom - winHeight - 4;

        Left = targetLeft;
        Top = targetTop;
    }

    public bool IsPointNearWindowOrAnchor(NtfsNative.POINT cursorPhysical, NtfsNative.POINT anchorPhysical)
    {
        // Check distance from the tray icon anchor where hover started
        int dxAnchor = Math.Abs(cursorPhysical.X - anchorPhysical.X);
        int dyAnchor = Math.Abs(cursorPhysical.Y - anchorPhysical.Y);
        if (dxAnchor <= 28 && dyAnchor <= 28)
            return true;

        var dpi = VisualTreeHelper.GetDpi(this);
        double dipX = cursorPhysical.X / dpi.DpiScaleX;
        double dipY = cursorPhysical.Y / dpi.DpiScaleY;

        return dipX >= Left - 16 &&
               dipX <= Left + ActualWidth + 16 &&
               dipY >= Top - 16 &&
               dipY <= Top + ActualHeight + 24;
    }
}
