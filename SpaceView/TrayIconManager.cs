using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Threading;
using SpaceView.Core;
using SpaceView.Native;

namespace SpaceView;

public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _customIcon;
    private readonly Action _toggleMainWindowAction;
    private readonly Action _rescanAction;
    private readonly Action _exitApplicationAction;

    internal static readonly TimeSpan PopupRetryDelay = TimeSpan.FromSeconds(5);

    private readonly Func<IHoverPopup> _popupFactory;
    private readonly Func<DateTime> _utcNow;
    private DateTime _popupRetryNotBefore = DateTime.MinValue;

    private IHoverPopup? _hoverWindow;
    private readonly DispatcherTimer _hoverWatchTimer;
    private NtfsNative.POINT _hoverAnchorPoint;
    private DateTime _lastHoverRefresh = DateTime.MinValue;
    private bool _disposed;

    private readonly FreeSpaceNotifier _notifier;
    private readonly Dispatcher _uiDispatcher;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public TrayIconManager(
        Action toggleMainWindowAction,
        Action rescanAction,
        Action exitApplicationAction)
        : this(toggleMainWindowAction, rescanAction, exitApplicationAction, () => new TrayHoverWindow(), () => DateTime.UtcNow)
    {
    }

    /// <summary>Lets tests supply the popup and the clock.</summary>
    internal TrayIconManager(
        Action toggleMainWindowAction,
        Action rescanAction,
        Action exitApplicationAction,
        Func<IHoverPopup> popupFactory,
        Func<DateTime> utcNow)
    {
        _popupFactory = popupFactory;
        _utcNow = utcNow;
        _toggleMainWindowAction = toggleMainWindowAction;
        _rescanAction = rescanAction;
        _exitApplicationAction = exitApplicationAction;

        _customIcon = CreateStorageTrayIcon();

        var contextMenu = new ContextMenuStrip();
        var showHideItem = new ToolStripMenuItem("Show / Hide SpaceView");
        showHideItem.Font = new Font(showHideItem.Font, FontStyle.Bold);
        showHideItem.Click += (_, _) => _toggleMainWindowAction();

        var rescanItem = new ToolStripMenuItem("Rescan Current Drive");
        rescanItem.Click += (_, _) => _rescanAction();

        var exitItem = new ToolStripMenuItem("Exit SpaceView");
        exitItem.Click += (_, _) => _exitApplicationAction();

        contextMenu.Items.Add(showHideItem);
        contextMenu.Items.Add(rescanItem);
        contextMenu.Items.Add(new ToolStripSeparator());
        contextMenu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = _customIcon,
            Visible = true,
            Text = string.Empty, // Empty so native text tooltip does not overlap custom hover window
            ContextMenuStrip = contextMenu
        };

        _notifyIcon.MouseMove += OnNotifyIconMouseMove;
        _notifyIcon.MouseClick += OnNotifyIconMouseClick;

        _hoverWatchTimer = new DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _hoverWatchTimer.Tick += OnHoverWatchTimerTick;

        _uiDispatcher = Dispatcher.CurrentDispatcher; // constructed on the UI thread
        _notifier = new FreeSpaceNotifier(() => new FreeSpaceNoticeWindow(), NoticeSuppressReason);
        FreeSpaceMonitor.Shared.ShiftCompleted += OnShiftCompleted;
    }

    public Icon AppIcon => _customIcon;

    /// <summary>Raised by the monitor on a pool thread.</summary>
    private void OnShiftCompleted(FreeSpaceShift shift) => _uiDispatcher.BeginInvoke(() => _notifier.Add(shift));

    private string? NoticeSuppressReason() =>
        _hoverWindow is { IsVisible: true } ? "the drive popup is open" : FreeSpaceNotifier.FullScreenReason();

    /// <summary>
    /// Runs on every mouse move over the tray icon, from inside WinForms' window procedure: nothing may escape it.
    /// If the popup cannot be created, shown or refreshed (for example Windows refuses a window class with
    /// "Not enough memory resources"), the error is logged once, the popup is discarded and no new attempt is made for
    /// <see cref="PopupRetryDelay"/>, so continuous mouse moves neither flood the log nor retry on every message.
    /// </summary>
    internal void OnNotifyIconMouseMove(object? sender, MouseEventArgs e)
    {
        if (_utcNow() < _popupRetryNotBefore)
            return;

        try
        {
            NtfsNative.GetCursorPos(out _hoverAnchorPoint);

            _hoverWindow ??= _popupFactory();

            if (!_hoverWindow.IsVisible)
            {
                _notifier.Dismiss(); // the popup covers the same corner
                _hoverWindow.Show();
                _hoverWindow.RefreshAndPositionNearCursor();
                _lastHoverRefresh = _utcNow();
                _hoverWatchTimer.Start();
            }
            else if ((_utcNow() - _lastHoverRefresh).TotalSeconds > 2.5)
            {
                _hoverWindow.RefreshAndPositionNearCursor();
                _lastHoverRefresh = _utcNow();
            }
        }
        catch (Exception ex)
        {
            DiscardPopupAfterFailure("Tray popup failed", ex, retryLater: true);
        }
    }

    internal void OnHoverWatchTimerTick(object? sender, EventArgs e)
    {
        try
        {
            if (_hoverWindow == null || !_hoverWindow.IsVisible)
            {
                _hoverWatchTimer.Stop();
                return;
            }

            if (NtfsNative.GetCursorPos(out var pt))
            {
                if (!_hoverWindow.IsPointNearWindowOrAnchor(pt, _hoverAnchorPoint))
                {
                    HideHoverPopup();
                }
            }
        }
        catch (Exception ex)
        {
            DiscardPopupAfterFailure("Tray popup watch failed", ex, retryLater: true);
        }
    }

    public void HideHoverPopup()
    {
        try
        {
            _hoverWatchTimer.Stop();
            if (_hoverWindow is { IsVisible: true })
            {
                _hoverWindow.Hide();
            }
        }
        catch (Exception ex)
        {
            DiscardPopupAfterFailure("Hiding the tray popup failed", ex, retryLater: false);
        }
    }

    internal void OnNotifyIconMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            HideHoverPopup(); // never throws, so the toggle below always runs
            _toggleMainWindowAction();
        }
    }

    /// <summary>Logs the failure, stops the timer and drops the popup (a new one is made on the next attempt).</summary>
    private void DiscardPopupAfterFailure(string what, Exception ex, bool retryLater)
    {
        AppLog.Error(what, ex);

        try { _hoverWatchTimer.Stop(); }
        catch { /* best effort */ }

        IHoverPopup? broken = _hoverWindow;
        _hoverWindow = null;
        if (broken != null)
        {
            try { broken.Close(); }
            catch { /* it is being thrown away anyway */ }
        }

        if (retryLater)
            _popupRetryNotBefore = _utcNow() + PopupRetryDelay;
    }

    private static Icon CreateStorageTrayIcon()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath) && System.IO.File.Exists(exePath))
            {
                Icon? associated = Icon.ExtractAssociatedIcon(exePath);
                if (associated != null)
                {
                    return associated;
                }
            }
        }
        catch
        {
            // Fallback to programmatic drawing if extraction fails
        }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            // Outer dark slate circle
            using var bgBrush = new SolidBrush(Color.FromArgb(255, 15, 23, 42));
            g.FillEllipse(bgBrush, 1, 1, 29, 29);

            // Usage pie segments
            using var cyanBrush = new SolidBrush(Color.FromArgb(255, 56, 189, 248));
            g.FillPie(cyanBrush, 3, 3, 25, 25, -90, 235);

            using var emeraldBrush = new SolidBrush(Color.FromArgb(255, 52, 211, 153));
            g.FillPie(emeraldBrush, 3, 3, 25, 25, 145, 125);

            // Inner cutout for donut gauge look
            using var centerBrush = new SolidBrush(Color.FromArgb(255, 15, 23, 42));
            g.FillEllipse(centerBrush, 10, 10, 11, 11);

            using var borderPen = new Pen(Color.FromArgb(255, 148, 163, 184), 1.5f);
            g.DrawEllipse(borderPen, 1.5f, 1.5f, 28f, 28f);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tempIcon = Icon.FromHandle(hIcon);
            return (Icon)tempIcon.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        FreeSpaceMonitor.Shared.ShiftCompleted -= OnShiftCompleted;
        _notifier.Dispose();

        _hoverWatchTimer.Stop();
        if (_hoverWindow != null)
        {
            _hoverWindow.Close();
            _hoverWindow = null;
        }

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _customIcon.Dispose();
    }
}
