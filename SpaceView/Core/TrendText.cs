using System.Globalization;

namespace SpaceView.Core;

/// <summary>Which way used space moved; decides the colour.</summary>
internal enum ChangeKind { None, Used, Freed }

/// <summary>One window on the popup's trend row, for example "5 min" and "+1.20 GB".</summary>
internal readonly record struct TrendPart(string Label, string Amount, ChangeKind Kind);

/// <summary>A line of the free space notice.</summary>
internal sealed record NoticeLine(string Prefix, string Amount, ChangeKind Kind, string Suffix)
{
    public string Text => Prefix + Amount + Suffix;
}

/// <summary>What the free space notice shows.</summary>
internal sealed record NoticeContent(IReadOnlyList<NoticeLine> Lines, string? Detail);

/// <summary>The wording of the trend row and of the notice.</summary>
internal static class TrendText
{
    public const string Collecting = "Trend: collecting…";
    private const long NoChangeBytes = 1L << 20;
    private const int MaxNoticeLines = 2;
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    /// <summary>The size of a change or a drive figure to about three digits ("1.20 GB", "340 MB"), without sign.</summary>
    public static string Compact(long bytes)
    {
        double value = Math.Abs((double)bytes);
        int unit = 0;
        while (value >= 1023.5 && unit < Units.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }
        string format = unit == 0 || value >= 99.95 ? "0" : value >= 9.995 ? "0.0" : "0.00";
        return $"{value.ToString(format, CultureInfo.CurrentCulture)} {Units[unit]}";
    }

    /// <summary>The window's own name when the history covers it, otherwise how much it does cover.</summary>
    public static string SpanLabel(TimeSpan span, TimeSpan window)
    {
        TimeSpan tolerance = TimeSpan.FromSeconds(30);
        if (span >= window - tolerance && span <= window + tolerance + tolerance)
            span = window;
        if (span.TotalSeconds < 60)
            return $"{(int)span.TotalSeconds} s";
        int minutes = (int)Math.Round(span.TotalMinutes);
        return minutes >= 60 && minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes} min";
    }

    private static TrendPart Part(SpaceChange change, TimeSpan window)
    {
        string label = SpanLabel(change.Span, window);
        if (Math.Abs(change.UsedDelta) < NoChangeBytes)
            return new TrendPart(label, "no change", ChangeKind.None);
        return change.UsedDelta > 0
            ? new TrendPart(label, "+" + Compact(change.UsedDelta), ChangeKind.Used)
            : new TrendPart(label, "−" + Compact(change.UsedDelta), ChangeKind.Freed);
    }

    /// <summary>Empty while there is too little history; one part when both windows cover the same time.</summary>
    public static IReadOnlyList<TrendPart> Parts(DriveTrend? trend)
    {
        var parts = new List<TrendPart>(2);
        if (trend?.Short is { } shortChange)
            parts.Add(Part(shortChange, FreeSpaceHistory.ShortWindow));
        if (trend?.Long is { } longChange)
        {
            TrendPart part = Part(longChange, FreeSpaceHistory.LongWindow);
            if (parts.Count == 0 || parts[0].Label != part.Label)
                parts.Add(part);
        }
        return parts;
    }

    public static NoticeContent Notice(IReadOnlyCollection<FreeSpaceShift> shifts, CultureInfo culture)
    {
        List<FreeSpaceShift> ordered = shifts
            .OrderByDescending(s => Math.Abs(s.NetFreeBytes))
            .ThenBy(s => s.Drive, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var lines = new List<NoticeLine>();
        foreach (FreeSpaceShift shift in ordered.Take(MaxNoticeLines))
        {
            bool freed = shift.NetFreeBytes > 0;
            int more = lines.Count == MaxNoticeLines - 1 ? ordered.Count - MaxNoticeLines : 0;
            lines.Add(new NoticeLine(
                shift.Drive.TrimEnd('\\') + "  ",
                Compact(shift.NetFreeBytes) + (freed ? " freed" : " used"),
                freed ? ChangeKind.Freed : ChangeKind.Used,
                more > 0 ? $"  +{more} more" : ""));
        }

        string? detail = ordered.Count == 1
            ? $"{TimeRange(ordered[0].Start, ordered[0].End, culture)}  •  {Compact(ordered[0].FreeBytes)} free"
            : null;
        return new NoticeContent(lines, detail);
    }

    /// <summary>"2:31 – 2:34 PM" in the user's short time format; a single time when both fall in the same minute.</summary>
    public static string TimeRange(DateTime start, DateTime end, CultureInfo culture)
    {
        string from = start.ToString("t", culture);
        string to = end.ToString("t", culture);
        if (from == to && start.Date == end.Date)
            return to;

        // Say AM/PM once when both share it and the culture puts it last
        string designator = start.Hour < 12 ? culture.DateTimeFormat.AMDesignator : culture.DateTimeFormat.PMDesignator;
        if (culture.DateTimeFormat.ShortTimePattern.EndsWith('t') && designator.Length > 0 &&
            (start.Hour < 12) == (end.Hour < 12) && from.EndsWith(designator, StringComparison.Ordinal))
            from = from[..^designator.Length].TrimEnd();
        return $"{from} – {to}";
    }
}
