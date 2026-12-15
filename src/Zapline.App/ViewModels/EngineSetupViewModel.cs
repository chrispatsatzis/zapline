using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Engine;

namespace Zapline.App.ViewModels;

/// <summary>Why the first-run window opened: nothing installed yet, or an installed engine Windows couldn't load (D4).</summary>
public enum EngineSetupMode
{
    Missing,
    CannotLoad,
}

public enum EngineSetupState
{
    Ready,
    Working,
    Failed,
    CannotLoad,
}

/// <summary>
/// Spec §9, D2–D4: the first-run playback-engine window. The install itself (download, verify, extract, stage, stamp) is
/// <see cref="EngineInstaller"/>, handed in as a delegate that runs on the thread pool; this class only shows its progress, its
/// fixed error texts and the buttons. Nothing downloads until Download is pressed.
/// </summary>
public sealed partial class EngineSetupViewModel : ObservableObject
{
    public const string MissingHeading = "Zapline needs its playback engine";

    /// <summary>D3.</summary>
    public const string MissingText =
        "Zapline plays video with libmpv, which isn't part of Zapline's download. Zapline gets it once from its publishers (about 50 MB): "
        + "libmpv from shinchiro's mpv builds on GitHub, and the Vulkan loader from LunarG. Zapline checks both files against pinned "
        + "SHA-256 checksums before using them.";

    /// <summary>D4.</summary>
    public const string CannotLoadHeading = "The playback engine couldn't start";

    public const string CannotLoadText =
        "Windows couldn't load Zapline's playback engine. A file may be damaged, or security software may have blocked it. "
        + "Download it again, or open the logs for the details.";

    /// <summary>D3 on macOS: Zapline's own build, published by .github/workflows/macos-libmpv.yml.</summary>
    public const string MacMissingText =
        "Zapline plays video with libmpv, which isn't part of Zapline's download. Zapline gets it once (about 25 MB) from Zapline's "
        + "releases on GitHub, where it's built from source with IINA's build scripts, and checks it against a pinned SHA-256 "
        + "checksum before using it.";

    /// <summary>D4 on macOS.</summary>
    public const string MacCannotLoadText =
        "macOS couldn't load Zapline's playback engine. A file may be damaged, or security software may have blocked it. "
        + "Download it again, or open the logs for the details.";

    public const string StillCannotLoad = "It still couldn't start after the download. The logs have the details.";

    public const string UnexpectedError = "Zapline couldn't set up its playback engine. Try again; the logs have the details.";

    private readonly Func<IProgress<EngineProgress>, CancellationToken, Task> _install;
    private readonly Action _openLogs;
    private readonly bool _macOS;
    private EngineSetupState _restState;
    private CancellationTokenSource? _cts;

    /// <param name="install">Runs the install on the thread pool (App: <c>EngineInstaller.InstallAsync</c> into the engine folder).</param>
    /// <param name="openLogs">Opens the logs folder (App: <see cref="Launcher.OpenFolder"/>).</param>
    /// <param name="macOS">macOS's explanations instead of Windows'.</param>
    public EngineSetupViewModel(EngineSetupMode mode, Func<IProgress<EngineProgress>, CancellationToken, Task> install, Action openLogs,
        bool macOS = false)
    {
        _install = install;
        _openLogs = openLogs;
        _macOS = macOS;
        _restState = mode == EngineSetupMode.CannotLoad ? EngineSetupState.CannotLoad : EngineSetupState.Ready;
        State = _restState;
    }

    /// <summary>Raised on the UI thread after a successful install: App creates the player and the main window.</summary>
    public event Action? Completed;

    public event Action? QuitRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking), nameof(Heading), nameof(Body), nameof(DownloadLabel), nameof(ShowOpenLogs))]
    public partial EngineSetupState State { get; private set; }

    /// <summary>0–100, determinate (no infinite animation anywhere in M5's UI).</summary>
    [ObservableProperty]
    public partial double ProgressValue { get; private set; }

    [ObservableProperty]
    public partial string? StatusText { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    public bool IsWorking => State == EngineSetupState.Working;

    public string Heading => _restState == EngineSetupState.CannotLoad ? CannotLoadHeading : MissingHeading;

    public string Body => (_restState == EngineSetupState.CannotLoad, _macOS) switch
    {
        (true, false) => CannotLoadText,
        (true, true) => MacCannotLoadText,
        (false, false) => MissingText,
        (false, true) => MacMissingText,
    };

    public string DownloadLabel => State switch
    {
        EngineSetupState.Failed => "Try again",
        EngineSetupState.CannotLoad => "Download again",
        _ => "Download",
    };

    public bool ShowOpenLogs => State is EngineSetupState.Failed or EngineSetupState.CannotLoad;

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (_cts is not null)
        {
            return;
        }

        var cts = _cts = new CancellationTokenSource();
        ErrorText = null;
        StatusText = "Connecting…";
        ProgressValue = 0;
        State = EngineSetupState.Working;
        try
        {
            await _install(new Progress<EngineProgress>(Report), cts.Token);
            _cts = null; // from here on, a late progress report is ignored
            ProgressValue = 100;
            StatusText = "Starting Zapline…";
            Completed?.Invoke();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            _cts = null;
            StatusText = null;
            State = _restState;
        }
        catch (EngineInstallException ex)
        {
            _cts = null;
            ErrorLog.Write("Playback engine download", ex);
            Fail(ex.Message); // fixed, user-facing text; never a URL
        }
        catch (Exception ex)
        {
            _cts = null;
            ErrorLog.Write("Playback engine download", ex);
            Fail(UnexpectedError);
        }
        finally
        {
            cts.Dispose();
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void Quit()
    {
        _cts?.Cancel();
        QuitRequested?.Invoke();
    }

    [RelayCommand]
    private void OpenLogs() => _openLogs();

    /// <summary>D4 after a download: the files are in place but the player still couldn't be created.</summary>
    public void ShowCannotLoad()
    {
        _restState = EngineSetupState.CannotLoad;
        StatusText = null;
        ErrorText = StillCannotLoad;
        State = EngineSetupState.CannotLoad;
        OnPropertyChanged(nameof(Heading));
        OnPropertyChanged(nameof(Body));
    }

    private void Fail(string message)
    {
        StatusText = null;
        ErrorText = message;
        State = EngineSetupState.Failed;
    }

    private void Report(EngineProgress p)
    {
        if (_cts is null)
        {
            return; // Progress<T> posts: a report can arrive after the install finished
        }

        var name = p.Pin.Name;
        StatusText = p.Stage switch
        {
            EngineStage.Downloading when p.BytesTotal is { } total =>
                string.Format(CultureInfo.CurrentCulture, "Downloading {0}… {1:0.0} of {2:0.0} MB", name, p.BytesDone / 1e6, total / 1e6),
            EngineStage.Downloading => string.Format(CultureInfo.CurrentCulture, "Downloading {0}… {1:0.0} MB", name, p.BytesDone / 1e6),
            EngineStage.Verifying => $"Checking {name}…",
            EngineStage.Extracting => $"Unpacking {name}…",
            _ => $"Installing {name}…",
        };
        ProgressValue = p.Stage != EngineStage.Downloading ? 100
            : p.BytesTotal is { } all && all > 0 ? Math.Min(100, 100.0 * p.BytesDone / all)
            : 0;
    }
}
