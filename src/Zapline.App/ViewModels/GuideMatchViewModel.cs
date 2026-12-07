using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Data.Sqlite;
using Zapline.Core.Epg;

namespace Zapline.App.ViewModels;

/// <summary>The "Choose guide channel" panel for one channel (Task 12, D9).</summary>
public sealed partial class GuideMatchViewModel(string channelKey, string channelName, EpgOverrides overrides, TimeProvider time,
    Func<bool, Task> changed) : ObservableObject, IDisposable
{
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(150);
    private CancellationTokenSource? _cts;

    public string ChannelName { get; } = channelName;

    /// <summary>A choice was made: the host closes its flyout.</summary>
    public event Action? Closed;

    [ObservableProperty]
    public partial GuideMatch? Current { get; private set; }

    [ObservableProperty]
    public partial string Text { get; set; } = "";

    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    public ObservableCollection<GuideChannelChoice> Results { get; } = [];

    public string CurrentText => Current is not { } m ? "" : GuideMatchText(m);

    public static string GuideMatchText(GuideMatch m) =>
        (m.XmltvId is null ? "No guide" : m.DisplayName ?? m.XmltvId)
        + (m.ChoiceMissing ? " (automatic: your choice isn't in the guide now)" : m.IsManual ? " (chosen)" : " (automatic)");

    /// <summary>A fixed line under the search box when the guide couldn't be read.</summary>
    [ObservableProperty]
    public partial string? Hint { get; private set; }

    private const string StorageHint = "The guide is being updated; try again.";

    private static bool IsStorageFailure(Exception ex) => ex is SqliteException or ObjectDisposedException or InvalidOperationException;

    public async Task InitializeAsync()
    {
        try
        {
            Current = await overrides.GetAsync(channelKey, CancellationToken.None);
            OnPropertyChanged(nameof(CurrentText));
            await SearchAsync("", CancellationToken.None);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            Hint = StorageHint; // Results stay as they were
        }
    }

    partial void OnTextChanged(string value)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        _ = DebouncedAsync(value, cts.Token);
    }

    private async Task DebouncedAsync(string text, CancellationToken ct)
    {
        try
        {
            await Task.Delay(Debounce, time, ct);
            await SearchAsync(text, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            Hint = StorageHint;
        }
    }

    private async Task SearchAsync(string text, CancellationToken ct)
    {
        var list = await overrides.SearchGuideChannelsAsync(text, time.GetUtcNow(), 50, ct);
        if (ct.IsCancellationRequested)
        {
            return;
        }

        Hint = null;
        Results.Clear();
        foreach (var c in Current?.XmltvId is { } id && text.Length == 0 ? list.OrderByDescending(c => c.XmltvId == id) : (IEnumerable<GuideChannelChoice>)list)
        {
            Results.Add(c);
        }
    }

    [RelayCommand]
    private async Task ChooseAsync(GuideChannelChoice? choice)
    {
        if (choice is null)
        {
            return;
        }

        if (await TryWriteAsync(() => overrides.SetAsync(channelKey, choice.XmltvId, time.GetUtcNow(), CancellationToken.None)))
        {
            Closed?.Invoke();
            await changed(!choice.HasProgrammes); // true: the guide must be fetched again to keep its programmes (D9)
        }
    }

    [RelayCommand]
    private async Task ChooseNoGuideAsync()
    {
        if (await TryWriteAsync(() => overrides.SetAsync(channelKey, null, time.GetUtcNow(), CancellationToken.None)))
        {
            Closed?.Invoke();
            await changed(false);
        }
    }

    [RelayCommand]
    private async Task ChooseAutomaticAsync()
    {
        if (await TryWriteAsync(() => overrides.ClearAsync(channelKey, CancellationToken.None)))
        {
            Closed?.Invoke();
            await changed(false);
        }
    }

    private async Task<bool> TryWriteAsync(Func<Task> write)
    {
        try
        {
            await write();
            return true;
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            Hint = StorageHint; // the panel stays open; nothing was changed
            return false;
        }
    }

    public void Dispose() => _cts?.Cancel();
}
