using System.Collections.ObjectModel;
using System.Reflection;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Models;
using Zapline.Core.Profiles;

namespace Zapline.App.ViewModels;

public sealed record HiddenCategoryItem(string Kind, string Key, string Name)
{
    public string KindText => Kind switch { ItemKind.Movie => "Movies", ItemKind.Series => "Series", _ => "Live" };
}

/// <summary>Settings → Playback, Guide, Library and About (Task 14).</summary>
public sealed partial class SettingsViewModel
{
    private bool _loadingPlayback;

    public ObservableCollection<HiddenCategoryItem> HiddenCategories { get; } = [];

    [ObservableProperty]
    public partial bool HardwareDecoding { get; set; }

    [ObservableProperty]
    public partial int BufferMegabytes { get; set; }

    [ObservableProperty]
    public partial string DefaultUserAgent { get; set; } = "";

    [ObservableProperty]
    public partial LiveFormatDefault DefaultLiveFormat { get; set; }

    /// <summary>0 = Automatic, 1 = TS, 2 = HLS: the box's index over <see cref="DefaultLiveFormat"/>.</summary>
    public int DefaultLiveFormatIndex
    {
        get => (int)DefaultLiveFormat;
        set => DefaultLiveFormat = (LiveFormatDefault)Math.Clamp(value, 0, 2);
    }

    /// <summary>True is "Automatic" (mpv deinterlace=auto), false "Off". Applied to the running player at once.</summary>
    [ObservableProperty]
    public partial bool DeinterlaceAuto { get; set; } = true;

    /// <summary>0 = Automatic, 1 = Off: the box's index over <see cref="DeinterlaceAuto"/>.</summary>
    public int DeinterlaceIndex
    {
        get => DeinterlaceAuto ? 0 : 1;
        set => DeinterlaceAuto = value != 1;
    }

    /// <summary>True is "Automatic" (re-space 24p film carried on a 30/60 fps timestamp grid), false "Off". Applied to the running player at once.</summary>
    [ObservableProperty]
    public partial bool EvenFilmTimingAuto { get; set; } = true;

    /// <summary>0 = Automatic, 1 = Off: the box's index over <see cref="EvenFilmTimingAuto"/>.</summary>
    public int EvenFilmTimingIndex
    {
        get => EvenFilmTimingAuto ? 0 : 1;
        set => EvenFilmTimingAuto = value != 1;
    }

    public string EvenFilmTimingNote => "Smooths films that a channel sends with uneven frame timing. Applies immediately; film mode (R) takes over while it is on.";

    public string DeinterlaceNote => "Deinterlacing applies immediately, without a restart. Film mode (R) turns it off while it is on.";

    /// <summary>D10: hardware decoding and the buffer are mpv options set when the player is created.</summary>
    public string PlaybackNote => "Changes apply the next time Zapline starts.";

    [ObservableProperty]
    public partial string? CacheText { get; private set; }

    public string Version => typeof(SettingsViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        .Split('+')[0] ?? "dev";

    /// <summary>M5: the shell's update state (Settings → About).</summary>
    public UpdatesViewModel Updates => _shell.Updates;

    public string VersionText => "Zapline " + Version;

    /// <summary>Decision 4's privacy line (a const can't be an x:Static target in compiled XAML: no field to load).</summary>
    public string UpdatesPrivacyText => UpdatesViewModel.PrivacyText;

    public string License => "Free software under GPL-3.0-or-later";

    public string DataFolder => _paths.DataRoot;

    public string LogsFolder => _paths.Logs;

    /// <summary>Called at the end of the constructor: the stored playback settings, without saving them back.</summary>
    private void LoadPlayback()
    {
        var playback = _store.Playback;
        _loadingPlayback = true;
        HardwareDecoding = playback.HardwareDecoding;
        BufferMegabytes = playback.ClampedBuffer;
        DefaultUserAgent = playback.DefaultUserAgent ?? "";
        DefaultLiveFormat = playback.DefaultLiveFormat;
        DeinterlaceAuto = playback.Deinterlace;
        EvenFilmTimingAuto = playback.EvenFilmTiming;
        _loadingPlayback = false;
    }

    /// <summary>Called from <see cref="RefreshAsync"/>: only the hidden categories of every kind, Live first.</summary>
    private async Task RefreshHiddenCategoriesAsync()
    {
        var rows = new List<HiddenCategoryItem>();
        if (_shell.Library is { } library)
        {
            foreach (var kind in new[] { ItemKind.Live, ItemKind.Movie, ItemKind.Series })
            {
                foreach (var row in await library.GetHiddenCategoryRowsAsync(kind, CancellationToken.None))
                {
                    if (row.Hidden) // the repository lists every category with its flag
                    {
                        rows.Add(new HiddenCategoryItem(kind, row.Key, row.Name));
                    }
                }
            }
        }

        HiddenCategories.Clear();
        foreach (var row in rows)
        {
            HiddenCategories.Add(row);
        }
    }

    [RelayCommand]
    private async Task UnhideAsync(HiddenCategoryItem? row)
    {
        if (row is null || _shell.Library is not { } library)
        {
            return;
        }

        await library.SetCategoryHiddenAsync(row.Kind, row.Key, false, CancellationToken.None);
        HiddenCategories.Remove(row);
        await _shell.OnCategoryUnhiddenAsync(row.Kind);
    }

    [RelayCommand]
    private async Task ClearImageCacheAsync()
    {
        var caches = ImageCaches.All.Append(LogoCache.Shared).OfType<LogoCache>().Distinct().ToList();
        var freed = await Task.Run(() =>
        {
            var before = caches.Sum(c => c.DiskBytes);
            foreach (var cache in caches)
            {
                cache.ClearDisk();
            }

            return before - caches.Sum(c => c.DiskBytes);
        });
        CacheText = $"Freed {freed / (1024.0 * 1024):0.#} MB";
    }

    // Starting Explorer is not free; keep it off the UI thread.
    [RelayCommand]
    private Task OpenDataFolderAsync() => Task.Run(() => _openFolder(DataFolder));

    [RelayCommand]
    private Task OpenLogsFolderAsync() => Task.Run(() => _openFolder(LogsFolder));

    partial void OnHardwareDecodingChanged(bool value) => SavePlayback();

    partial void OnBufferMegabytesChanged(int value) => SavePlayback();

    /// <summary>The user-agent box saves once typing pauses, not on every keystroke (a pending save still runs when the page is left).</summary>
    public static readonly TimeSpan UserAgentSaveDelay = TimeSpan.FromMilliseconds(500);

    private CancellationTokenSource? _userAgentSave;

    partial void OnDefaultUserAgentChanged(string value)
    {
        if (_loadingPlayback)
        {
            return;
        }

        _userAgentSave?.Cancel();
        var cts = _userAgentSave = new CancellationTokenSource();
        _ = SaveUserAgentLaterAsync(cts.Token);
    }

    private async Task SaveUserAgentLaterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(UserAgentSaveDelay, _time, ct);
        }
        catch (OperationCanceledException)
        {
            return; // a newer keystroke owns the save
        }

        SavePlayback();
    }

    partial void OnDeinterlaceAutoChanged(bool value)
    {
        OnPropertyChanged(nameof(DeinterlaceIndex));
        if (_loadingPlayback)
        {
            return;
        }

        _shell.Player.Player.SetDeinterlace(value); // queued on the player worker; takes effect on the running stream
        SavePlayback();
    }

    partial void OnEvenFilmTimingAutoChanged(bool value)
    {
        OnPropertyChanged(nameof(EvenFilmTimingIndex));
        if (_loadingPlayback)
        {
            return;
        }

        _shell.Player.Player.SetEvenFilmTiming(value); // queued on the player worker; takes effect on the running stream
        SavePlayback();
    }

    partial void OnDefaultLiveFormatChanged(LiveFormatDefault value)
    {
        OnPropertyChanged(nameof(DefaultLiveFormatIndex));
        SavePlayback();
    }

    private readonly SemaphoreSlim _saveGate = new(1, 1);

    private async void SavePlayback()
    {
        if (_loadingPlayback)
        {
            return;
        }

        // Saves run one at a time, each from the values as they are when its turn comes, so an older snapshot can't land last.
        await _saveGate.WaitAsync();
        try
        {
            var settings = new PlaybackSettings(HardwareDecoding, BufferMegabytes, string.IsNullOrWhiteSpace(DefaultUserAgent) ? null : DefaultUserAgent.Trim(),
                DefaultLiveFormat, DeinterlaceAuto, EvenFilmTimingAuto);
            await Task.Run(() => _store.SetPlayback(settings));
        }
        catch (Exception ex) when (ex is SettingsReadOnlyException or IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't save that setting. Check that Zapline can write to its data folder.";
        }
        finally
        {
            _saveGate.Release();
        }
    }
}
