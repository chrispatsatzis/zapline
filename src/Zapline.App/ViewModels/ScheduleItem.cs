using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

/// <summary>Guide times as the UI writes them: 24-hour local time of the injected clock's zone.</summary>
public static class GuideText
{
    public static string Time(DateTimeOffset t, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(t, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string Range(ProgrammeInfo p, TimeZoneInfo zone) => $"{Time(p.Start, zone)} – {Time(p.End, zone)}";

    public static string Left(ProgrammeInfo p, DateTimeOffset now) =>
        Math.Max(1, (int)Math.Ceiling((p.End - now).TotalMinutes)) is var m && m >= 90
            ? string.Create(CultureInfo.InvariantCulture, $"{m / 60} h {m % 60:00} min left")
            : string.Create(CultureInfo.InvariantCulture, $"{m} min left");

    /// <summary>"Today", "Tomorrow", "Yesterday", else "Sat 6 Dec" (current culture), in the clock's zone.</summary>
    public static string Day(DateTimeOffset t, TimeZoneInfo zone, DateTimeOffset now)
    {
        var day = TimeZoneInfo.ConvertTime(t, zone);
        var days = (day.Date - TimeZoneInfo.ConvertTime(now, zone).Date).Days;
        return days switch
        {
            0 => "Today",
            1 => "Tomorrow",
            -1 => "Yesterday",
            _ => day.ToString("ddd d MMM", CultureInfo.CurrentCulture),
        };
    }
}

/// <summary>One programme of the detail pane's day schedule.</summary>
public sealed partial class ScheduleItem(ProgrammeInfo programme, TimeZoneInfo zone) : ObservableObject
{
    public ProgrammeInfo Programme { get; } = programme;

    public string TimeText { get; } = GuideText.Time(programme.Start, zone);

    public string Title => Programme.Title;

    public string? Description => Programme.Description;

    [ObservableProperty]
    public partial bool IsNow { get; set; }

    [ObservableProperty]
    public partial bool IsPast { get; set; }

    internal void Update(DateTimeOffset now)
    {
        IsNow = Programme.IsOn(now);
        IsPast = Programme.End <= now;
    }
}
