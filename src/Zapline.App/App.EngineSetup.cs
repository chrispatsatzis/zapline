using Avalonia.Controls.ApplicationLifetimes;
using Zapline.App.Services;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Core;
using Zapline.Core.Engine;
using Zapline.Player;

namespace Zapline.App;

public sealed partial class App
{
    private static PlayerStart StartWindowsPlayer()
    {
        var engine = PlaybackEngine.Prepare(AppContext.BaseDirectory);
        return engine.IsReady ? TryCreatePlayer(engine) : new PlayerStart(engine, null, null);
    }

    /// <summary>
    /// Creates the player. In a packaged build (and Zapline.app) a libmpv that can't be loaded becomes
    /// <see cref="PlayerStart.LoadError"/> (D4); in dev, CI and plain publish folders every failure surfaces as before.
    /// </summary>
    private static PlayerStart TryCreatePlayer(PlaybackEngine engine)
    {
        if (!engine.Location.IsPackaged)
        {
            return new PlayerStart(engine, new PlayerService(PlayerOptions()), null);
        }

        // macOS: dyld's own reason (a damaged or missing dylib) for the log; the runtime's fallback message lists only its probing.
        if (OperatingSystem.IsMacOS() && Zapline.Player.Mpv.MpvLibrary.TryLoad() is { } error)
        {
            return new PlayerStart(engine, null, new DllNotFoundException(error));
        }

        try
        {
            return new PlayerStart(engine, new PlayerService(PlayerOptions()), null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return new PlayerStart(engine, null, ex);
        }
    }

    /// <summary>
    /// Spec §9, D2–D4: the first-run window. Download runs <see cref="EngineInstaller"/> on the pool into the engine folder; once it
    /// succeeds the player is created on the pool, the main window opens and this window closes. If the player still can't be
    /// created, the window shows D4's state, and "Download again" replaces the files.
    /// </summary>
    private static EngineSetupWindow ShowEngineSetup(IClassicDesktopStyleApplicationLifetime desktop, AppPaths paths, PlayerStart start)
    {
        var engine = start.Engine ?? throw new InvalidOperationException("Engine setup requires an engine location.");
        var replaceFiles = start.LoadError is not null; // D4: present but unloadable, so the next install replaces every DLL
        if (start.LoadError is { } error)
        {
            ErrorLog.Write("Playback engine", error);
        }

        var http = CreateHttpClient(maxConnectionsPerServer: 2);
        var installer = new EngineInstaller(http, TimeProvider.System);
        var vm = new EngineSetupViewModel(
            replaceFiles ? EngineSetupMode.CannotLoad : EngineSetupMode.Missing,
            (progress, ct) => Task.Run(async () =>
            {
                if (replaceFiles)
                {
                    EngineState.Reset(engine.Location.Directory, engine.Pins);
                }

                await installer.InstallAsync(engine.Location.Directory, engine.Pins, progress, ct).ConfigureAwait(false);
            }, ct),
            () => Launcher.OpenFolder(paths.Logs),
            macOS: OperatingSystem.IsMacOS());
        var window = new EngineSetupWindow { DataContext = vm };
        var closed = false;
        window.Closed += (_, _) =>
        {
            closed = true;
            http.Dispose();
        };
        vm.QuitRequested += () => desktop.Shutdown();
        vm.Completed += async () =>
        {
            try
            {
                var created = await Task.Run(() => TryCreatePlayer(engine)); // libmpv's load and mpv_initialize: off the UI thread
                if (closed)
                {
                    created.Player?.Dispose();
                    return;
                }

                if (created.Player is { } player)
                {
                    var main = CreateMainWindow(desktop, paths, player);
                    desktop.MainWindow = main;
                    main.Show(); // the lifetime only shows the first MainWindow itself
                    window.Close();
                    return;
                }

                ErrorLog.Write("Playback engine", created.LoadError!);
            }
            catch (Exception ex)
            {
                ErrorLog.Write("Starting the player", ex); // async void: never let it escape
            }

            replaceFiles = true;
            vm.ShowCannotLoad();
        };
        return window;
    }
}
