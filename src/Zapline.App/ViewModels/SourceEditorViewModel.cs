using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.Core.Models;
using Zapline.Core.Sources.Xtream;

namespace Zapline.App.ViewModels;

/// <summary>Inline Edit for one source (deviation 7). Secret fields always start empty; empty keeps the stored value.</summary>
public sealed partial class SourceEditorViewModel(Profile profile, SettingsViewModel owner, SourceItem row) : ObservableObject
{
    public static readonly IReadOnlyList<int> RefreshChoices = [6, 12, 24, 48];

    public Profile Original { get; } = profile;

    public bool IsXtream => Original.Kind == SourceKind.Xtream;

    public bool IsM3uUrl => Original.Kind == SourceKind.M3uUrl;

    public bool IsM3uFile => Original.Kind == SourceKind.M3uFile;

    [ObservableProperty]
    public partial string Name { get; set; } = profile.Name;

    [ObservableProperty]
    public partial string UserAgent { get; set; } = profile.UserAgent;

    [ObservableProperty]
    public partial LiveFormat LiveFormat { get; set; } = profile.LiveFormat;

    /// <summary>0 = TS, 1 = HLS: the Live format box's index.</summary>
    public int LiveFormatIndex
    {
        get => LiveFormat == LiveFormat.M3u8 ? 1 : 0;
        set => LiveFormat = value == 1 ? LiveFormat.M3u8 : LiveFormat.Ts;
    }

    partial void OnLiveFormatChanged(LiveFormat value) => OnPropertyChanged(nameof(LiveFormatIndex));

    [ObservableProperty]
    public partial int RefreshHours { get; set; } = profile.RefreshHours <= 0 ? 24 : profile.RefreshHours;

    [ObservableProperty]
    public partial string Server { get; set; } = profile.XtreamServer ?? "";

    /// <summary>Empty: keep the stored username (shown as the placeholder "Unchanged"; D11: nothing is read back from DPAPI).</summary>
    [ObservableProperty]
    public partial string Username { get; set; } = "";

    /// <summary>Empty: keep the stored password.</summary>
    [ObservableProperty]
    public partial string Password { get; set; } = "";

    /// <summary>Empty: keep the stored playlist link.</summary>
    [ObservableProperty]
    public partial string M3uUrl { get; set; } = "";

    [ObservableProperty]
    public partial string M3uFilePath { get; set; } = profile.M3uFilePath ?? "";

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial bool IsSaving { get; set; }

    [RelayCommand]
    private async Task SaveAsync()
    {
        Error = Validate();
        if (Error is not null)
        {
            return;
        }

        IsSaving = true;
        try
        {
            Error = await owner.SaveSourceAsync(this, row);
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void Cancel() => row.Editor = null;

    internal bool ConnectionChanged => (IsXtream && (!string.Equals(Server.Trim(), Original.XtreamServer, StringComparison.Ordinal)
                                                   || Username.Length > 0 || Password.Length > 0))
                                       || (IsM3uUrl && M3uUrl.Trim().Length > 0)
                                       || (IsM3uFile && !string.Equals(M3uFilePath.Trim(), Original.M3uFilePath, StringComparison.Ordinal));

    private string? Validate()
    {
        if (Name.Trim().Length == 0)
        {
            return "Enter a name.";
        }

        if (IsXtream && !XtreamAddress.TryParse(Server, out _))
        {
            return "Enter the server address your provider gave you, e.g. http://example.com:8080"; // onboarding's rule and text
        }

        if (IsM3uUrl && M3uUrl.Trim().Length > 0 && !(Uri.TryCreate(M3uUrl.Trim(), UriKind.Absolute, out var m) && m.Scheme is "http" or "https"))
        {
            return "Enter an http(s) playlist link.";
        }

        return null;
    }
}
