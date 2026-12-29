using System.Windows.Media;

namespace SpaceView.Models;

/// <summary>
/// The shared, frozen brushes (and pens) used by the view models and the tray windows.
/// <para>
/// Creating any DispatcherObject (a brush, even one frozen straight away) on a thread creates a Dispatcher for that
/// thread, together with a hidden HwndWrapper window whose window class name is unique. Thread-pool threads are retired
/// after a while but their window class atoms are not, so view models that create brushes on background threads (the
/// drive probe runs every 60 s) slowly fill the session's atom table, and eventually other programs cannot start.
/// View models therefore never create brushes: they look them up here. <see cref="Initialize"/> creates all of them on
/// the UI thread at startup, so that the static initialiser can never run first on a pool thread.
/// </para>
/// </summary>
internal static class UsageBrushes
{
    private static readonly SolidColorBrush DriveHigh = Create(239, 68, 68);     // Coral red, >= 90% used
    private static readonly SolidColorBrush DriveMedium = Create(245, 158, 11);  // Amber, >= 75% used
    private static readonly SolidColorBrush DriveLow = Create(56, 189, 248);     // Sky cyan-blue, healthy

    private static readonly SolidColorBrush ParentHigh = Create(244, 63, 94);    // Rose, >= 50% of parent
    private static readonly SolidColorBrush ParentMedHigh = Create(245, 158, 11);// Amber, >= 25%
    private static readonly SolidColorBrush ParentMed = Create(56, 189, 248);    // Sky blue, >= 10%
    private static readonly SolidColorBrush ParentLow = Create(52, 211, 153);    // Emerald

    /// <summary>Cached memory in the memory popup (#475569).</summary>
    public static SolidColorBrush Cached { get; } = Create(71, 85, 105);

    /// <summary>Used space grew (#F59E0B), shrank (#34D399) or stayed put (#94A3B8).</summary>
    public static SolidColorBrush TrendUsed { get; } = Create(245, 158, 11);
    public static SolidColorBrush TrendFreed { get; } = Create(52, 211, 153);
    public static SolidColorBrush Muted { get; } = Create(148, 163, 184);
    /// <summary>The main text of the free space notice (#F1F5F9).</summary>
    public static SolidColorBrush NoticeText { get; } = Create(241, 245, 249);

    public static System.Windows.Media.Pen SparklinePen { get; } = CreatePen(Create(56, 189, 248), 1.2);
    public static System.Windows.Media.Pen SparklineAxisPen { get; } = CreatePen(Create(51, 65, 85), 1.0);

    public static SolidColorBrush ForChange(Core.ChangeKind kind) =>
        kind == Core.ChangeKind.Used ? TrendUsed :
        kind == Core.ChangeKind.Freed ? TrendFreed : Muted;

    /// <summary>Creates every shared brush. Call on the UI thread at startup, before any background work starts.</summary>
    public static void Initialize()
    {
        // Explicit, because an otherwise unused read of a static field may be optimised away
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(UsageBrushes).TypeHandle);
    }

    public static SolidColorBrush ForDriveUsage(double usedPercent) =>
        usedPercent >= 90.0 ? DriveHigh :
        usedPercent >= 75.0 ? DriveMedium : DriveLow;

    public static SolidColorBrush ForPercentOfParent(double percent) =>
        percent >= 50.0 ? ParentHigh :
        percent >= 25.0 ? ParentMedHigh :
        percent >= 10.0 ? ParentMed : ParentLow;

    private static System.Windows.Media.Pen CreatePen(SolidColorBrush brush, double thickness)
    {
        var pen = new System.Windows.Media.Pen(brush, thickness) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    private static SolidColorBrush Create(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
