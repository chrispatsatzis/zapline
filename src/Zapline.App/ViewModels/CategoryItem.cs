using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.Core.Storage;

namespace Zapline.App.ViewModels;

public sealed partial class CategoryItem(string key, string name, string? glyph, ChannelQuery query) : ObservableObject
{
    public const string FavoritesKey = "@favorites";
    public const string RecentKey = "@recent";
    public const string AllKey = "@all";

    public string Key { get; } = key;

    public string Name { get; } = name;

    /// <summary>Icon for pinned entries; null for provider categories.</summary>
    public string? Glyph { get; } = glyph;

    public bool IsPinned => Glyph is not null;

    public bool CanHide => !IsPinned;

    public ChannelQuery Query { get; } = query;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    public partial int Count { get; set; }

    /// <summary>False while a slow first sync has listed this category but not yet delivered its channels.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    public partial bool IsLoaded { get; set; } = true;

    /// <summary>Not loaded and nothing to show yet: its count is unknown, not zero ("…", dimmed).</summary>
    public bool IsPending => !IsLoaded && Count == 0;

    public string CountText => IsPending ? "…" : Count.ToString("N0", CultureInfo.CurrentCulture);
}
