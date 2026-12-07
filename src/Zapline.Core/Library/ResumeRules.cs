using System.Globalization;

namespace Zapline.Core.Library;

/// <summary>Spec §5.6 thresholds, in one place for the repository, the session and the view models.</summary>
public static class ResumeRules
{
    /// <summary>Resume is offered only past this position.</summary>
    public const double MinSeconds = 30;

    /// <summary>At this fraction of the duration a title counts as watched.</summary>
    public const double WatchedFraction = 0.9;

    /// <summary>"Next episode" appears this close to the end.</summary>
    public const double NextEpisodeLeadSeconds = 30;

    public static bool IsWatched(double position, double? duration) =>
        duration is > 0 && position >= duration.Value * WatchedFraction;

    public static bool OffersResume(double position, double? duration) => position > MinSeconds && !IsWatched(position, duration);

    public static double? Fraction(double position, double? duration) =>
        duration is > 0 ? Math.Clamp(position / duration.Value, 0, 1) : null;

    public static bool InNextEpisodeWindow(double position, double? duration) =>
        duration is > 0 && position >= duration.Value - NextEpisodeLeadSeconds;

    /// <summary>"1:02:05", "1:05", "0:00".</summary>
    public static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return t.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{t.Minutes}:{t.Seconds:00}");
    }
}
