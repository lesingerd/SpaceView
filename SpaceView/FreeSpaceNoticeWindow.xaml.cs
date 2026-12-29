using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SpaceView.Core;
using SpaceView.Models;

namespace SpaceView;

/// <summary>
/// The small strip above the tray that reports a large change in free space. It never takes focus, lets clicks through
/// and is not in Alt+Tab or the taskbar. One instance is reused for every notice.
/// </summary>
public partial class FreeSpaceNoticeWindow : Window, IFreeSpaceNotice
{
    private const double GapDips = 8;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private int _generation; // a fade out that has been overtaken must not hide the window

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    public FreeSpaceNoticeWindow()
    {
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr handle = new WindowInteropHelper(this).Handle;
        SetWindowLong(handle, GWL_EXSTYLE,
            GetWindowLong(handle, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT);
    }

    internal void SetContent(NoticeContent content)
    {
        LinesPanel.Children.Clear();
        foreach (NoticeLine line in content.Lines)
        {
            var text = new TextBlock
            {
                Foreground = UsageBrushes.NoticeText,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            text.Inlines.Add(new Run(line.Prefix));
            text.Inlines.Add(new Run(line.Amount) { Foreground = UsageBrushes.ForChange(line.Kind) });
            if (line.Suffix.Length > 0)
                text.Inlines.Add(new Run(line.Suffix) { Foreground = UsageBrushes.Muted, FontWeight = FontWeights.Normal });
            LinesPanel.Children.Add(text);
        }

        DetailText.Text = content.Detail ?? "";
        DetailText.Visibility = content.Detail == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void IFreeSpaceNotice.Present(NoticeContent content)
    {
        _generation++;
        SetContent(content);
        if (!IsVisible)
        {
            BeginAnimation(OpacityProperty, null);
            Opacity = 0;
            Show();
        }
        PlaceAboveTray();
        BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(150)));
    }

    void IFreeSpaceNotice.Dismiss()
    {
        if (!IsVisible)
            return;

        int generation = ++_generation;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(200));
        fade.Completed += (_, _) =>
        {
            try
            {
                if (generation == _generation)
                    Hide();
            }
            catch (Exception ex)
            {
                AppLog.Error("Hiding the free space notice failed", ex);
            }
        };
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>
    /// Bottom right of the primary screen's working area (top right with the taskbar at the top). Worked out in the
    /// window's own pixels, so no DIP conversion of screen coordinates is involved; a second pass covers a DPI change
    /// caused by the first move.
    /// </summary>
    private void PlaceAboveTray()
    {
        var screen = System.Windows.Forms.Screen.PrimaryScreen;
        if (screen == null)
            return;

        IntPtr handle = new WindowInteropHelper(this).Handle;
        for (int pass = 0; pass < 2; pass++)
        {
            UpdateLayout();
            if (!GetWindowRect(handle, out RECT rect))
                return;

            int gap = (int)Math.Round(GapDips * VisualTreeHelper.GetDpi(this).DpiScaleX);
            var area = screen.WorkingArea;
            int x = area.Right - (rect.Right - rect.Left) - gap;
            int y = area.Top > screen.Bounds.Top ? area.Top + gap : area.Bottom - (rect.Bottom - rect.Top) - gap;
            SetWindowPos(handle, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }
}
