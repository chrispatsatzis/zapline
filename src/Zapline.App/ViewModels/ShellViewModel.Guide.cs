using System.Globalization;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources;

namespace Zapline.App.ViewModels;

/// <summary>Deviation 9: the guide settings the Guide's ⋯ menu offers until Settings lands in M4.</summary>
public sealed partial class ShellViewModel
{
    public const string GuideAddressHelpText = "Enter an http(s) address or the full path of a guide file.";
    private const string SaveSettingsFailedText = "Couldn't save that setting. Check that Zapline can write to its data folder.";
    private bool _loadingGuideSettings;

    /// <summary>The active profile's guide time offset (deviation 1: applied when reading, no download). Decimal because
    /// it binds to <c>NumericUpDown.Value</c> (<c>decimal?</c>).</summary>
    [ObservableProperty]
    public partial decimal GuideOffsetHours { get; set; }

    /// <summary>Whether the profile has its own guide address. The address itself is never read back into the UI.</summary>
    [ObservableProperty]
    public partial bool HasGuideAddress { get; set; }

    /// <summary>The address being typed (cleared once saved).</summary>
    [ObservableProperty]
    public partial string GuideAddressText { get; set; } = "";

    [ObservableProperty]
    public partial string? GuideAddressError { get; set; }

    partial void OnGuideOffsetHoursChanged(decimal value)
    {
        if (!_loadingGuideSettings)
        {
            Forget(ApplyGuideOffsetAsync(value));
        }
    }

    /// <summary>Reads the profile's guide settings for the menu (DPAPI off the UI thread).</summary>
    private async Task LoadGuideSettingsAsync(Profile profile)
    {
        _loadingGuideSettings = true;
        try
        {
            GuideOffsetHours = (decimal)profile.EpgOffsetHours;
        }
        finally
        {
            _loadingGuideSettings = false;
        }

        GuideAddressText = "";
        GuideAddressError = null;
        try
        {
            HasGuideAddress = await Task.Run(() => _store.GetSecrets(profile).XmltvUrl is not null);
        }
        catch (Exception ex) when (ex is CryptographicException or SourceException or IOException)
        {
            HasGuideAddress = false; // unreadable on this PC: setting a new one replaces it
        }
    }

    private async Task ApplyGuideOffsetAsync(decimal value)
    {
        if (_store.Active is not { } profile)
        {
            return;
        }

        var hours = Math.Clamp(Math.Round((double)value * 2, MidpointRounding.AwayFromZero) / 2, -12, 14);
        if ((decimal)hours != value)
        {
            _loadingGuideSettings = true;
            try
            {
                GuideOffsetHours = (decimal)hours; // snap the box to what is stored
            }
            finally
            {
                _loadingGuideSettings = false;
            }
        }

        try
        {
            await Task.Run(() => _store.SetEpgOffset(profile.Id, hours));
        }
        catch (SettingsReadOnlyException ex)
        {
            ShowBanner(ex.Message, error: true);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowBanner(SaveSettingsFailedText, error: true);
            return;
        }

        if (_epg is { } epg)
        {
            epg.Offset = TimeSpan.FromHours(hours);
        }

        if (_live is { } live)
        {
            await live.GuideChangedAsync();
        }

        if (_guide is { } guide)
        {
            await guide.GuideChangedAsync();
        }
    }

    [RelayCommand]
    private async Task SaveGuideAddressAsync()
    {
        if (_store.Active is not { } profile)
        {
            return;
        }

        var text = GuideAddressText.Trim();
        if (!EpgSources.IsValidAddress(text))
        {
            GuideAddressError = GuideAddressHelpText;
            return;
        }

        try
        {
            await Task.Run(() => _store.SetXmltvUrl(profile.Id, text));
        }
        catch (SettingsReadOnlyException ex)
        {
            GuideAddressError = ex.Message;
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            GuideAddressError = SaveSettingsFailedText;
            return;
        }

        GuideAddressText = "";
        GuideAddressError = null;
        HasGuideAddress = true;
        await UpdateGuideAfterAddressChangeAsync(profile);
    }

    [RelayCommand]
    private async Task ClearGuideAddressAsync()
    {
        if (_store.Active is not { } profile)
        {
            return;
        }

        try
        {
            await Task.Run(() => _store.SetXmltvUrl(profile.Id, null));
        }
        catch (Exception ex) when (ex is SettingsReadOnlyException or IOException or UnauthorizedAccessException)
        {
            GuideAddressError = ex is SettingsReadOnlyException ? ex.Message : SaveSettingsFailedText;
            return;
        }

        HasGuideAddress = false;
        GuideAddressError = null;
        await UpdateGuideAfterAddressChangeAsync(profile);
    }

    /// <summary>A new source for the guide: update now, after the run in progress (which used the old one) if there is one.</summary>
    private async Task UpdateGuideAfterAddressChangeAsync(Profile profile)
    {
        if (IsGuideSyncing)
        {
            _guideRerun = true;
            _guideCts?.Cancel();
            return;
        }

        await RunGuideAsync(profile, manual: true);
    }

    /// <summary>The Guide header's status line.</summary>
    private async Task RefreshGuideStatusAsync()
    {
        if (_guide is not { } guide || _store.Active is not { } profile)
        {
            return;
        }

        try
        {
            var last = await _sync.GetLastGuideResultAsync(profile);
            var success = await _sync.GetLastGuideSuccessAsync(profile);
            if (ReferenceEquals(guide, _guide))
            {
                guide.StatusText = GuideResultText.Status(last, success, _time.GetUtcNow(), CultureInfo.CurrentCulture);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorLog.Write("Guide status", ex);
        }
    }
}
