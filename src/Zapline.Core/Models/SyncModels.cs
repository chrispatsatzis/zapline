namespace Zapline.Core.Models;

public enum SyncPhase
{
    Connecting,
    Downloading,
    Saving,
    Finishing,
}

/// <param name="Items">Channels received so far.</param>
/// <param name="TotalBytes">Null when the server sent no Content-Length (or for Xtream JSON).</param>
/// <param name="Step">What the source is doing right now ("Getting channels"), or null for the phase's default wording.</param>
/// <param name="StepIndex">With <paramref name="StepCount"/>: "category n of m" while fetching per category.</param>
/// <param name="Usable">True once part of the catalog has been swapped in (a partial catalog the user can already browse);
/// set by the sync service, never by a source.</param>
/// <param name="Remaining">Estimated time left, or null while there is not enough to estimate from.</param>
/// <param name="Noun">What <paramref name="Items"/> counts ("channels", "programmes", "movies", "series").</param>
/// <param name="TotalKnown">False while <paramref name="StepCount"/> is only what the source has listed so far (its
/// category list is still arriving), so "n of m" would be wrong.</param>
public sealed record SyncProgress(SyncPhase Phase, int Items, long BytesRead, long? TotalBytes,
    string? Step = null, int StepIndex = 0, int StepCount = 0, bool Usable = false,
    TimeSpan? Remaining = null, bool TotalKnown = true, string Noun = "channels");

/// <summary>The one place sync progress becomes text, so onboarding and the Live banner say the same thing.</summary>
public static class SyncProgressText
{
    /// <summary>"Step · n of m categories (or bytes) · N channels · about 12 min left", or null when the source gave no step text.</summary>
    public static string? Format(SyncProgress p, IFormatProvider culture)
    {
        if (p.Step is null)
        {
            return null;
        }

        var parts = new List<string> { p.Step };
        if (Categories(p, culture) is { } categories)
        {
            parts.Add(categories);
        }
        else if (p.BytesRead > 0)
        {
            parts.Add(p.TotalBytes is > 0 and var total
                ? Bytes(p.BytesRead, culture) + " of " + Bytes(total, culture)
                : Bytes(p.BytesRead, culture));
        }

        if (p.Items > 0)
        {
            parts.Add(string.Create(culture, $"{p.Items:N0} {p.Noun}"));
        }

        if (Left(p, culture) is { } left)
        {
            parts.Add(left);
        }

        return string.Join(" · ", parts);
    }

    /// <summary>The Live banner while a first sync keeps filling a catalog the user is already browsing.</summary>
    public static string Banner(SyncProgress p, IFormatProvider culture)
    {
        if (!p.Usable)
        {
            return Format(p, culture)
                   ?? (p.Phase == SyncPhase.Downloading ? string.Create(culture, $"Updating channels… {p.Items:N0}") : "Updating channels…");
        }

        var parts = new List<string> { "Still loading" };
        if (Categories(p, culture) is { } categories)
        {
            parts.Add(categories);
        }

        if (p.Items > 0)
        {
            parts.Add(string.Create(culture, $"{p.Items:N0} {p.Noun}"));
        }

        if (Left(p, culture) is { } left)
        {
            parts.Add(left);
        }

        return string.Join(" · ", parts);
    }

    private static string? Categories(SyncProgress p, IFormatProvider culture) => p.StepCount switch
    {
        <= 0 => null,
        _ when p.TotalKnown => string.Create(culture, $"{p.StepIndex:N0} of {p.StepCount:N0} categories"),
        _ => string.Create(culture, $"{p.StepIndex:N0} categories"),
    };

    private static string? Left(SyncProgress p, IFormatProvider culture)
    {
        if (p.Remaining is not { } left)
        {
            return null;
        }

        var minutes = (int)Math.Ceiling(left.TotalMinutes);
        return minutes switch
        {
            <= 1 => "less than a minute left",
            < 60 => string.Create(culture, $"about {minutes} min left"),
            _ => string.Create(culture, $"about {minutes / 60} h {minutes % 60:00} min left"),
        };
    }

    public static string Bytes(long bytes, IFormatProvider culture) => bytes switch
    {
        >= 1_000_000 => string.Create(culture, $"{bytes / 1_048_576.0:0.0} MB"),
        >= 1024 => string.Create(culture, $"{bytes / 1024.0:0} KB"),
        _ => string.Create(culture, $"{bytes} B"),
    };
}

/// <summary>What a finished sync says about categories it could not fetch (the banner and the wizard share these words).</summary>
public static class SyncResultText
{
    /// <summary>"3 categories couldn't be loaded", "The category list was cut short", or null when everything arrived.</summary>
    public static string? NotLoaded(SyncResult r, IFormatProvider culture) => r switch
    {
        { NotLoadedCategories: 1 } => "1 category couldn't be loaded",
        { NotLoadedCategories: > 1 } => string.Create(culture, $"{r.NotLoadedCategories:N0} categories couldn't be loaded"),
        { Incomplete: true } => "The category list was cut short",
        _ => null,
    };

    /// <summary>"N categories kept from last time", or null.</summary>
    public static string? Kept(SyncResult r, IFormatProvider culture) => r.KeptCategories switch
    {
        <= 0 => null,
        1 => "1 category kept from last time",
        _ => string.Create(culture, $"{r.KeptCategories:N0} categories kept from last time"),
    };

    /// <summary>The banner after a sync that succeeded: "Updated · 28,000 channels · 2 categories kept from last time".</summary>
    public static (string Text, bool IsError) Banner(SyncResult r, IFormatProvider culture)
    {
        var parts = new List<string> { r.Incomplete ? string.Create(culture, $"Loaded {r.Channels:N0} channels") : string.Create(culture, $"Updated · {r.Channels:N0} channels") };
        if (Kept(r, culture) is { } kept)
        {
            parts.Add(kept);
        }

        if (NotLoaded(r, culture) is { } notLoaded)
        {
            parts.Add(notLoaded);
        }

        // An error banner stays until dismissed and offers Retry: what could not be loaded is worth a second go.
        return (string.Join(" · ", parts), r.Incomplete || r.NotLoadedCategories > 0);
    }
}

/// <summary>Spec §7.1, plus CredentialsNeeded (§4.7, DPAPI decryption failed).</summary>
public enum SyncErrorKind
{
    AuthFailed,
    AccountExpired,
    Unreachable,
    Timeout,
    InvalidFormat,
    Cancelled,
    CredentialsNeeded,
    SettingsReadOnly,
    StorageFailed,
}

/// <param name="KeptCategories">A refresh could not fetch these categories and kept their channels from the last sync.</param>
/// <param name="NotLoadedCategories">Categories that could not be fetched and have nothing complete to show: they stay "not loaded".</param>
/// <param name="Incomplete">A first sync that committed what it got but not everything (categories failed, or the category
/// list was cut short): the catalog is browsable but the sync is not recorded as done, so a retry runs the whole sync again.</param>
/// <param name="Movies">M3U: movies filed from the same playlist (not shown until M4).</param>
public sealed record SyncResult(
    bool Success,
    int Channels,
    int Categories,
    int Skipped,
    int SkippedVod,
    TimeSpan Duration,
    DateTimeOffset FinishedAt,
    SyncErrorKind? Error = null,
    string? Message = null,
    int KeptCategories = 0,
    int NotLoadedCategories = 0,
    bool Incomplete = false,
    int Movies = 0)
{
    public static string Describe(SyncErrorKind kind) => kind switch
    {
        SyncErrorKind.AuthFailed => "The provider rejected the username or password.",
        SyncErrorKind.AccountExpired => "The provider account has expired or is disabled.",
        SyncErrorKind.Unreachable => "Couldn't reach the provider. Check the address and your connection.",
        SyncErrorKind.Timeout => "The provider took too long to answer.",
        SyncErrorKind.InvalidFormat => "That doesn't look like a playlist.",
        SyncErrorKind.Cancelled => "Sync was cancelled.",
        SyncErrorKind.CredentialsNeeded => $"Saved credentials can't be read on this {(OperatingSystem.IsMacOS() ? "Mac" : "PC")}. Enter them again.",
        SyncErrorKind.SettingsReadOnly => "Settings were written by a newer Zapline, so new credentials can't be saved. Update Zapline to sync this source.",
        SyncErrorKind.StorageFailed => "Couldn't save the channel list. Check that Zapline can write to its data folder, then try again.",
        _ => "Sync failed.",
    };
}
