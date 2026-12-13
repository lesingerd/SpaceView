using SpaceView.Native;

namespace SpaceView;

/// <summary>What <see cref="TrayIconManager"/> needs from the tray popup; a seam so tests can supply a failing one.</summary>
internal interface IHoverPopup
{
    bool IsVisible { get; }
    void Show();
    void Hide();
    void Close();
    void RefreshAndPositionNearCursor();
    bool IsPointNearWindowOrAnchor(NtfsNative.POINT cursorPhysical, NtfsNative.POINT anchorPhysical);
}
