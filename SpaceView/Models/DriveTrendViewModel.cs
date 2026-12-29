using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using SpaceView.Core;

namespace SpaceView.Models;

/// <summary>
/// The trend row of one drive card. The popup keeps one per drive and updates it in place, so a refresh neither rebuilds
/// the cards nor closes an open tooltip. UI thread only.
/// </summary>
public sealed class DriveTrendViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string FirstLabel { get; private set; } = "";
    public string FirstAmount { get; private set; } = "";
    public SolidColorBrush FirstBrush { get; private set; } = UsageBrushes.Muted;
    public string Separator { get; private set; } = "";
    public string SecondLabel { get; private set; } = "";
    public string SecondAmount { get; private set; } = "";
    public SolidColorBrush SecondBrush { get; private set; } = UsageBrushes.Muted;
    public UsedPoint[] Points { get; private set; } = [];
    public Visibility DataVisibility { get; private set; } = Visibility.Collapsed;
    public Visibility CollectingVisibility { get; private set; } = Visibility.Visible;
    public static string CollectingText => TrendText.Collecting;

    /// <summary>The row as plain text.</summary>
    public string Text => DataVisibility == Visibility.Visible
        ? $"{FirstLabel}{FirstAmount}{Separator}{SecondLabel}{SecondAmount}"
        : CollectingText;

    internal void Update(DriveTrend? trend)
    {
        IReadOnlyList<TrendPart> parts = TrendText.Parts(trend);
        bool any = parts.Count > 0;
        bool two = parts.Count > 1;

        FirstLabel = any ? parts[0].Label + "  " : "";
        FirstAmount = any ? parts[0].Amount : "";
        FirstBrush = any ? UsageBrushes.ForChange(parts[0].Kind) : UsageBrushes.Muted;
        Separator = two ? "   •   " : "";
        SecondLabel = two ? parts[1].Label + "  " : "";
        SecondAmount = two ? parts[1].Amount : "";
        SecondBrush = two ? UsageBrushes.ForChange(parts[1].Kind) : UsageBrushes.Muted;
        Points = any ? trend!.Points : [];
        DataVisibility = any ? Visibility.Visible : Visibility.Collapsed;
        CollectingVisibility = any ? Visibility.Collapsed : Visibility.Visible;

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty)); // all of them
    }
}
