using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

/// <summary>One virtualized row. Created as a placeholder (skeleton) and filled in place when its page arrives.</summary>
public sealed partial class ChannelItem(int index) : ObservableObject
{
    public int Index { get; } = index;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NumberText))]
    public partial bool IsLoaded { get; set; }

    [ObservableProperty]
    public partial string Key { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NumberText))]
    public partial int Number { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string? Logo { get; set; }

    [ObservableProperty]
    public partial string CategoryKey { get; set; } = "";

    [ObservableProperty]
    public partial bool IsFavorite { get; set; }

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    public string NumberText => IsLoaded ? Number.ToString(CultureInfo.InvariantCulture) : "";

    /// <param name="logo">The logo URL ready to fetch: credential placeholders already filled (null: none usable).</param>
    internal void Fill(ChannelSummary s, string? playingKey, string? logo)
    {
        Key = s.Key;
        Number = s.Number;
        Name = s.Name;
        Logo = logo;
        CategoryKey = s.CategoryKey;
        IsFavorite = s.IsFavorite;
        IsPlaying = s.Key == playingKey;
        IsLoaded = true;
    }

    /// <summary>The programme on now (spec §6.3 row: title + thin progress); null without guide data.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNow))]
    public partial string? NowTitle { get; set; }

    /// <summary>0…1 through the programme on now.</summary>
    [ObservableProperty]
    public partial double NowProgress { get; set; }

    public bool HasNow => NowTitle is not null;

    internal DateTimeOffset? NowStart { get; private set; }

    internal DateTimeOffset? NowEnd { get; private set; }

    internal void SetNow(ProgrammeInfo? programme, DateTimeOffset now)
    {
        NowStart = programme?.Start;
        NowEnd = programme?.End;
        NowProgress = programme?.Progress(now) ?? 0;
        NowTitle = programme?.Title;
    }

    /// <summary>The Guide's programmes for this row in the fetched window (null: not fetched yet; empty: none).</summary>
    [ObservableProperty]
    public partial IReadOnlyList<ProgrammeInfo>? Programmes { get; set; }
}
