using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Epg;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

/// <summary>
/// Spec §4.5 "EPG refresh works the same way, independently" plus the library phase (deviation 5): after the
/// channels, the guide and then the library, each only when stale, one at a time. Automatic runs are silent
/// (deviation 8); "Update TV guide now" reports in the banner.
/// </summary>
public sealed partial class ShellViewModel
{
    private const string GuideFailedText = "Updating the TV guide failed.";
    private CancellationTokenSource? _guideCts;
    private bool _guideRerun;
    private CancellationTokenSource? _libraryCts;
    private int _backgroundGeneration;
    private bool _followUpsRunning;
    private int _followUpsAgain; // asked while the chain ran: 1 an automatic check, 2 a manual one
    private EpgRepository? _epg;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(ActivityText))]
    [NotifyCanExecuteChangedFor(nameof(UpdateGuideCommand))]
    public partial bool IsGuideSyncing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivityText))]
    public partial string? GuideSyncText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(ActivityText))]
    public partial bool IsLibrarySyncing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActivityText))]
    public partial string? LibrarySyncText { get; set; }

    /// <summary>The profile the running guide refresh belongs to (null when none runs).</summary>
    public string? GuideSyncProfileId { get; private set; }

    /// <summary>The title-bar chip: something is being fetched in the background.</summary>
    public bool IsBusy => IsSyncing || IsGuideSyncing || IsLibrarySyncing;

    /// <summary>The chip's text: the channel sync first, then the guide, then the library.</summary>
    public string? ActivityText => IsSyncing ? SyncText : IsGuideSyncing ? GuideSyncText : IsLibrarySyncing ? LibrarySyncText : null;

    /// <summary>The profile's guide reader (offset applied); null before a profile is open.</summary>
    public EpgRepository? Epg => _epg;

    [RelayCommand(CanExecute = nameof(CanUpdateGuide))]
    private async Task UpdateGuideAsync()
    {
        if (_store.Active is { } profile)
        {
            await RunGuideAsync(profile, manual: true);
        }
    }

    private bool CanUpdateGuide() => !IsGuideSyncing;

    /// <summary>
    /// After the channels: the guide if stale, then the stale library kinds. One chain at a time; a request that arrives while
    /// the chain runs (a Refresh that stopped the library phase, say) makes it go round once more when it ends. Automatic
    /// checks leave a recently failed guide or kind alone (<see cref="SyncService.RetryBackoff"/>); a manual one does not.
    /// </summary>
    private async Task RunFollowUpsAsync(Profile profile, bool manual = false)
    {
        if (!_timings.FollowUps || _disposed)
        {
            return;
        }

        if (_followUpsRunning)
        {
            _followUpsAgain = Math.Max(_followUpsAgain, manual ? 2 : 1);
            return;
        }

        _followUpsRunning = true;
        var generation = _backgroundGeneration;
        try
        {
            while (true)
            {
                await RunFollowUpsOnceAsync(profile, generation, manual);
                if (_followUpsAgain == 0 || generation != _backgroundGeneration || _disposed)
                {
                    break;
                }

                manual = _followUpsAgain == 2;
                _followUpsAgain = 0;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLog.Write("Background refresh check", ex); // best effort: the next hourly check retries
        }
        finally
        {
            if (generation == _backgroundGeneration)
            {
                _followUpsRunning = false; // otherwise CancelBackground already reset it, and a newer run may own the flag
                _followUpsAgain = 0;
            }
        }
    }

    private async Task RunFollowUpsOnceAsync(Profile profile, int generation, bool manual)
    {
        if (!IsGuideSyncing && await _sync.IsGuideStaleAsync(profile, automatic: !manual)
            && generation == _backgroundGeneration && _store.Active?.Id == profile.Id) // the profile may have changed during the check
        {
            await RunGuideAsync(profile, manual: false);
        }

        if (generation == _backgroundGeneration && _store.Active?.Id == profile.Id && !IsLibrarySyncing
            && await _sync.GetStaleLibraryKindsAsync(profile, automatic: !manual) is { Count: > 0 } kinds
            && generation == _backgroundGeneration && _store.Active?.Id == profile.Id)
        {
            await RunLibraryAsync(profile, kinds);
        }
    }

    private async Task RunGuideAsync(Profile profile, bool manual)
    {
        if (IsGuideSyncing || _disposed)
        {
            return;
        }

        var generation = _backgroundGeneration;
        _guideCts?.Dispose(); // the previous run finished, or was cancelled by CancelBackground
        var cts = _guideCts = new CancellationTokenSource();
        IsGuideSyncing = true;
        GuideSyncProfileId = profile.Id;
        GuideSyncText = GuideResultText.Step + "…"; // GuideSync.Step (internal to Core)
        var progress = new Progress<SyncProgress>(p =>
        {
            if (generation == _backgroundGeneration)
            {
                GuideSyncText = SyncProgressText.Format(p, CultureInfo.CurrentCulture) ?? GuideResultText.Step + "…";
            }
        });

        GuideResult? result;
        try
        {
            result = await _sync.RefreshGuideAsync(profile, progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            result = null;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("TV guide", ex); // SyncService reports failures as results; this is the last line of defence
            result = new GuideResult(false, 0, 0, 0, 0, false, TimeSpan.Zero, _time.GetUtcNow(), null, GuideFailedText);
        }

        if (generation != _backgroundGeneration)
        {
            return; // the profile changed: the new owner reset the state
        }

        IsGuideSyncing = false;
        GuideSyncText = null;
        GuideSyncProfileId = null;
        if (_guideRerun && _store.Active is { } active && active.Id == profile.Id)
        {
            _guideRerun = false;
            Forget(RunGuideAsync(active, manual: true)); // the guide address changed while this run was going
            return;
        }

        if (result is null || result.Error == SyncErrorKind.Cancelled || _store.Active?.Id != profile.Id)
        {
            return;
        }

        if (manual)
        {
            var (text, isError) = GuideResultText.Banner(result, CultureInfo.CurrentCulture);
            ShowBanner(text, error: isError);
        }
        else if (!result.Success && !result.NoSource)
        {
            ErrorLog.Note("TV guide", result.Message ?? GuideFailedText); // deviation 8: no banner for automatic runs
        }

        await RefreshGuideStatusAsync();
    }

    private async Task RunLibraryAsync(Profile profile, IReadOnlyCollection<string> kinds)
    {
        var generation = _backgroundGeneration;
        _libraryCts?.Dispose();
        var cts = _libraryCts = new CancellationTokenSource();
        IsLibrarySyncing = true;
        LibrarySyncText = "Getting movies and series…";
        var progress = new Progress<SyncProgress>(p =>
        {
            if (generation == _backgroundGeneration)
            {
                LibrarySyncText = SyncProgressText.Format(p, CultureInfo.CurrentCulture) ?? "Getting movies and series…";
            }
        });

        LibraryResult? result = null;
        try
        {
            result = await _sync.SyncLibraryAsync(profile, progress, cts.Token, kinds);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Library", ex);
        }

        if (generation != _backgroundGeneration)
        {
            return;
        }

        IsLibrarySyncing = false;
        LibrarySyncText = null;
        foreach (var failed in result?.Kinds.Where(k => !k.Success && k.Error != SyncErrorKind.Cancelled) ?? [])
        {
            ErrorLog.Note("Library " + failed.Kind, failed.Message ?? "failed");
        }
    }

    /// <summary>The profile changed or the app is closing: background refreshes stop and their state is dropped.</summary>
    private void CancelBackground()
    {
        _backgroundGeneration++;
        _guideRerun = false;
        _guideCts?.Cancel(); // cancelled before disposal, so a run still unwinding sees a cancelled token, never a disposed one
        _guideCts?.Dispose();
        _guideCts = null;
        _libraryCts?.Cancel();
        _libraryCts?.Dispose();
        _libraryCts = null;
        IsGuideSyncing = false;
        GuideSyncText = null;
        GuideSyncProfileId = null;
        IsLibrarySyncing = false;
        LibrarySyncText = null;
        _followUpsRunning = false;
        _followUpsAgain = 0;
    }

    private async Task OnGuideSwappedAsync(string profileId)
    {
        if (_live is { } live && live.Profile.Id == profileId)
        {
            await live.GuideChangedAsync();
        }

        if (_guide is { } guide && _live?.Profile.Id == profileId)
        {
            await guide.GuideChangedAsync();
        }
    }
}
