namespace Zapline.Core.Models;

/// <summary>A programme as the UI sees it: times already shifted by the profile's guide offset.</summary>
public sealed record ProgrammeInfo(DateTimeOffset Start, DateTimeOffset End, string Title, string? Description)
{
    public bool IsOn(DateTimeOffset now) => Start <= now && now < End;

    /// <summary>0…1 through the programme at <paramref name="now"/>.</summary>
    public double Progress(DateTimeOffset now) =>
        End <= Start ? 0 : Math.Clamp((now - Start).TotalSeconds / (End - Start).TotalSeconds, 0, 1);
}

public sealed record NowNext(ProgrammeInfo? Now, ProgrammeInfo? Next)
{
    public static readonly NowNext None = new(null, null);
}

/// <param name="GuideChannels">Guide channels stored (all of the file's, plus any kept).</param>
/// <param name="MatchedChannels">Catalog channels that now have a guide channel.</param>
/// <param name="Truncated">The file broke off: what was parsed was kept (deviation 4).</param>
/// <param name="NoSource">The profile has no guide address, no Xtream account and no playlist guide.</param>
public sealed record GuideResult(
    bool Success,
    int Programmes,
    int GuideChannels,
    int MatchedChannels,
    int Skipped,
    bool Truncated,
    TimeSpan Duration,
    DateTimeOffset FinishedAt,
    SyncErrorKind? Error = null,
    string? Message = null,
    bool NoSource = false);

/// <summary>The one place guide results become text (banner and the Guide header).</summary>
public static class GuideResultText
{
    public const string NoSourceText = "No TV guide address for this source.";

    /// <summary>The guide phase's step name, shared by the sync progress and the shell's chip.</summary>
    public const string Step = "Getting the TV guide";

    public static (string Text, bool IsError) Banner(GuideResult r, IFormatProvider culture) => r switch
    {
        { NoSource: true } => (NoSourceText + " Add one from the Guide's ⋯ menu.", true),
        { Success: false } => ("Couldn't update the TV guide: " + (r.Message ?? "Updating the TV guide failed."), true),
        { MatchedChannels: 0 } => ("TV guide updated, but none of its channels match yours", true),
        { Truncated: true } => (string.Create(culture, $"TV guide partly loaded · {r.MatchedChannels:N0} channels · the guide file was cut short"), true),
        _ => (string.Create(culture, $"TV guide updated · {r.MatchedChannels:N0} channels · {r.Programmes:N0} programmes"), false),
    };

    /// <summary>The Guide header's status line.</summary>
    public static string Status(GuideResult? last, DateTimeOffset? lastSuccess, DateTimeOffset now, IFormatProvider culture)
    {
        var age = lastSuccess is { } s ? Ago(now - s, culture) : null;
        return last switch
        {
            null => "The TV guide hasn't been loaded yet.",
            { NoSource: true } => NoSourceText,
            { Success: false } when age is null => "Couldn't load the TV guide: " + last.Message,
            { Success: false } => $"Guide from {age} · the last update failed: {last.Message}",
            { Truncated: true } => string.Create(culture, $"Guide partly loaded {age} · {last.MatchedChannels:N0} channels"),
            _ => string.Create(culture, $"Guide updated {age} · {last.MatchedChannels:N0} channels"),
        };
    }

    private static string Ago(TimeSpan t, IFormatProvider culture) => t switch
    {
        { TotalMinutes: < 1 } => "just now",
        { TotalHours: < 1 } => string.Create(culture, $"{(int)t.TotalMinutes} min ago"),
        { TotalDays: < 1 } => string.Create(culture, $"{(int)t.TotalHours} h ago"),
        _ => string.Create(culture, $"{(int)t.TotalDays} d ago"),
    };
}

/// <summary>One kind of a library run (movies or series).</summary>
public sealed record LibraryKindResult(string Kind, bool Success, int Items, int Categories, SyncErrorKind? Error = null, string? Message = null);

/// <summary>A library phase (deviation 5): each kind succeeds or fails on its own.</summary>
public sealed record LibraryResult(IReadOnlyList<LibraryKindResult> Kinds, TimeSpan Duration, DateTimeOffset FinishedAt)
{
    public bool Success => Kinds.Count > 0 && Kinds.All(k => k.Success);

    public int Movies => Kinds.Where(k => k.Kind == ItemKind.Movie).Sum(k => k.Items);

    public int Series => Kinds.Where(k => k.Kind == ItemKind.Series).Sum(k => k.Items);
}
