using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using SpaceView.Core;

namespace SpaceView;

/// <summary>What <see cref="FreeSpaceNotifier"/> needs from the notice window; a seam so tests can supply a fake.</summary>
internal interface IFreeSpaceNotice
{
    void Present(NoticeContent content);
    void Dismiss();
    void Close();
}

/// <summary>
/// Decides when the free space notice is shown: shifts that arrive close together are combined, one arriving while the
/// notice is up updates it, and it stays away from full-screen apps and the open tray popup. UI thread only. One window is
/// made on first use and reused; if it fails it is logged and discarded.
/// </summary>
internal sealed class FreeSpaceNotifier : IDisposable
{
    public static readonly TimeSpan CombineDelay = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan VisibleTime = TimeSpan.FromSeconds(4);

    private readonly Func<IFreeSpaceNotice> _factory;
    private readonly Func<string?> _suppressReason;
    private readonly DispatcherTimer _combineTimer;
    private readonly DispatcherTimer _holdTimer;
    private readonly Dictionary<string, FreeSpaceShift> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FreeSpaceShift> _shown = new(StringComparer.OrdinalIgnoreCase);
    private IFreeSpaceNotice? _window;
    private bool _showing;
    private bool _disposed;

    /// <param name="suppressReason">Why a notice must not be shown right now, or null when it may.</param>
    public FreeSpaceNotifier(Func<IFreeSpaceNotice> factory, Func<string?> suppressReason)
    {
        _factory = factory;
        _suppressReason = suppressReason;
        _combineTimer = new DispatcherTimer { Interval = CombineDelay };
        _combineTimer.Tick += (_, _) => ShowPending();
        _holdTimer = new DispatcherTimer { Interval = VisibleTime };
        _holdTimer.Tick += (_, _) => Dismiss();
    }

    public void Add(FreeSpaceShift shift)
    {
        if (_disposed)
            return;

        if (_showing)
        {
            _shown[shift.Drive] = shift;
            Present();
        }
        else
        {
            _pending[shift.Drive] = shift;
            if (!_combineTimer.IsEnabled)
                _combineTimer.Start();
        }
    }

    internal void ShowPending()
    {
        _combineTimer.Stop();
        if (_pending.Count == 0)
            return;

        _shown.Clear();
        foreach (var pair in _pending)
            _shown[pair.Key] = pair.Value;
        _pending.Clear();
        Present();
    }

    private void Present()
    {
        try
        {
            string? reason = _suppressReason();
            if (reason != null)
            {
                AppLog.Info($"Free space notice for {string.Join(", ", _shown.Keys)} skipped: {reason}");
                Dismiss();
                return;
            }

            _window ??= _factory();
            _window.Present(TrendText.Notice(_shown.Values, CultureInfo.CurrentCulture));
            _showing = true;
            _holdTimer.Stop();
            _holdTimer.Start(); // the visible time starts again
        }
        catch (Exception ex)
        {
            Discard("Free space notice failed", ex);
        }
    }

    /// <summary>Takes the notice down (its time is up, or something else needs the corner). Never throws.</summary>
    public void Dismiss()
    {
        _holdTimer.Stop();
        if (!_showing)
            return;
        _showing = false;

        try
        {
            _window?.Dismiss();
        }
        catch (Exception ex)
        {
            Discard("Hiding the free space notice failed", ex);
        }
    }

    private void Discard(string what, Exception ex)
    {
        AppLog.Error(what, ex);
        _holdTimer.Stop();
        _showing = false;

        IFreeSpaceNotice? broken = _window;
        _window = null;
        try { broken?.Close(); }
        catch { /* it is being thrown away anyway */ }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _combineTimer.Stop();
        _holdTimer.Stop();
        try { _window?.Close(); }
        catch (Exception ex) { AppLog.Error("Closing the free space notice failed", ex); }
        _window = null;
    }

    [DllImport("shell32.dll")]
    private static extern int SHQueryUserNotificationState(out int state);

    /// <summary>A reason to stay quiet when a full-screen app, game or presentation is up; otherwise null.</summary>
    public static string? FullScreenReason()
    {
        if (SHQueryUserNotificationState(out int state) != 0)
            return null;
        return state switch
        {
            2 => "a full-screen application is running",     // QUNS_BUSY
            3 => "a full-screen Direct3D application is running", // QUNS_RUNNING_D3D_FULL_SCREEN
            4 => "presentation mode is on",                  // QUNS_PRESENTATION_MODE
            _ => null,
        };
    }
}
