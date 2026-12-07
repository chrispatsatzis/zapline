using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

public sealed partial class LibraryCategoryItem(string key, string name, string? glyph, LibraryQuery query) : ObservableObject
{
    public const string ContinueKey = "@continue";
    public const string FavoritesKey = "@favorites";
    public const string AllKey = "@all";

    public string Key { get; } = key;

    public string Name { get; } = name;

    public string? Glyph { get; } = glyph;

    public bool IsPinned => Glyph is not null;

    public bool CanHide => !IsPinned;

    public LibraryQuery Query { get; } = query;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int Count { get; set; }

    public string CountText => Count.ToString("N0", CultureInfo.CurrentCulture);
}
