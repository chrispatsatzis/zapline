using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Models;
using Zapline.Core.Sources.Xtream;

namespace Zapline.App.ViewModels;

/// <summary>D11 account card. Text only; built from <see cref="XtreamAccount"/>, which holds no credentials.</summary>
public sealed record AccountInfo(string Status, string Expires, string Connections, string Trial, string Formats)
{
    public static AccountInfo From(XtreamAccount a, CultureInfo culture) => new(
        a.Status,
        a.ExpiresAt is { } e ? e.ToLocalTime().ToString("d", culture) : "Never",
        a.MaxConnections is { } max ? $"{a.ActiveConnections ?? 0} of {max} in use" : "Not reported",
        a.IsTrial ? "Yes" : "No",
        a.AllowedFormats.Count == 0 ? "Not reported"
            : string.Join(", ", a.AllowedFormats.Select(f => f.Equals("m3u8", StringComparison.OrdinalIgnoreCase) ? "HLS" : f.ToUpperInvariant())));
}

/// <summary>One row of Settings → Sources.</summary>
public sealed partial class SourceItem(Profile profile, bool isActive, SettingsViewModel owner) : ObservableObject
{
    public Profile Profile { get; private set; } = profile;

    /// <summary>A refresh keeps the row (and an open editor); only the stored record behind it is replaced.</summary>
    internal void Update(Profile current)
    {
        Profile = current;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(AddressText));
    }

    public string Id => Profile.Id;

    public string Name => Profile.Name;

    public bool IsActive { get; } = isActive;

    public string KindText => Profile.Kind switch
    {
        SourceKind.Xtream => "Xtream",
        SourceKind.M3uUrl => "M3U link",
        _ => "M3U file",
    };

    /// <summary>Host and port for Xtream, the file name for a file; an M3U link's address is a secret (spec §4.7).</summary>
    public string AddressText => Profile.Kind switch
    {
        SourceKind.Xtream when Uri.TryCreate(Profile.XtreamServer, UriKind.Absolute, out var u) => u.IsDefaultPort ? u.Host : $"{u.Host}:{u.Port}",
        SourceKind.M3uFile => Path.GetFileName(Profile.M3uFilePath) ?? "",
        _ => "Address hidden",
    };

    [ObservableProperty]
    public partial string LastSyncText { get; set; } = "Never updated";

    [ObservableProperty]
    public partial string? LastResultText { get; set; }

    [ObservableProperty]
    public partial AccountInfo? Account { get; private set; }

    [ObservableProperty]
    public partial string? AccountError { get; private set; }

    [ObservableProperty]
    public partial bool IsCheckingAccount { get; private set; }

    [ObservableProperty]
    public partial SourceEditorViewModel? Editor { get; set; }

    public bool CanRefresh => IsActive;

    public bool CanSwitch => !IsActive;

    public bool CanCheckAccount => Profile.Kind == SourceKind.Xtream;

    [RelayCommand]
    private Task RefreshAsync() => owner.RefreshActiveAsync();

    [RelayCommand]
    private Task SwitchToAsync() => owner.SwitchToAsync(this);

    [RelayCommand]
    private void Edit() => Editor = new SourceEditorViewModel(Profile, owner, this);

    [RelayCommand]
    private Task DeleteAsync() => owner.DeleteAsync(this);

    [RelayCommand]
    private async Task CheckAccountAsync()
    {
        IsCheckingAccount = true;
        AccountError = null;
        try
        {
            Account = await owner.CheckAccountAsync(Profile);
        }
        catch (Zapline.Core.Sources.SourceException ex)
        {
            Account = null;
            AccountError = ex.Message; // fixed M2 texts, never a URL or credential
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Account check", ex);
            Account = null;
            AccountError = "Couldn't check the account. Try again.";
        }
        finally
        {
            IsCheckingAccount = false;
        }
    }
}
