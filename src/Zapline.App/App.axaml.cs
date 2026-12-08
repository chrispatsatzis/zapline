using System.Net;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Zapline.App.Services;
using Zapline.App.Spike;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Core;
using Zapline.Core.Profiles;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Sync;
using Zapline.Player;

namespace Zapline.App;

public sealed partial class App : Application
{
    /// <summary>Set by <see cref="Program.Main"/> when started with --spike.</summary>
    public static SpikeOptions? Spike { get; set; }


    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var paths = AppPaths.ForCurrentProcess();
            paths.EnsureCreated();
            InstallCrashBackstops(paths);
            var store = ProfileStore.Load(paths, SecretProtectors.ForCurrentPlatform());
            var http = CreateHttpClient();
            var logos = LogoCache.Shared = new LogoCache(http, paths.ImageCache);
            ImageCaches.Create(http, paths);
            _ = Task.Run(async () =>
            {
                await Task.Delay(TrimDiskDelay).ConfigureAwait(false); // housekeeping, not startup work
                logos.TrimDisk();
                foreach (var cache in ImageCaches.All)
                {
                    cache.TrimDisk();
                }
            });
            // The catalog sync gets its own connection pool: its parallel category requests (and the long-lived bulk list)
            // must not occupy the connections the logo cache needs, or the channel logos stop loading during a sync.
            var catalogHttp = CreateCatalogHttpClient();
            var sync = new SyncService(store, paths, catalogHttp, TimeProvider.System);

            var player = JoinPlayerCreation();
            player.SetEvenFilmTiming(store.Playback.EvenFilmTiming); // queued on the worker; a plain property of the player, not an mpv option
            var playerVm = new PlayerViewModel(player, player.Mpv, store);
            var shell = new ShellViewModel(store, sync, playerVm, http, TimeProvider.System);
            var window = new MainWindow { DataContext = shell };
            desktop.MainWindow = window;

            // The window (and with it the GL render context) is closed before Exit fires,
            // so the render context is freed before the mpv handle is destroyed (M1).
            desktop.Exit += (_, _) =>
            {
                shell.FlushVod(TimeSpan.FromSeconds(2)); // the last resume point, off the UI thread, bounded
                playerVm.FlushAudioSettings();
                player.Dispose();
                // After the player (M1's order). The shell first: it stops the sync and the timers the service serves.
                shell.Dispose();
                sync.Dispose(); // closes every profile database: a clean WAL checkpoint
                logos.Dispose();
                foreach (var cache in ImageCaches.All)
                {
                    cache.Dispose();
                }

                catalogHttp.Dispose();
            };

            if (Spike is { } spike)
            {
                new SpikeRunner(spike, player, playerVm, window.Video, desktop).Start();
            }
            else
            {
                window.Opened += async (_, _) =>
                {
                    try
                    {
                        await shell.StartAsync();
                    }
                    catch (Exception ex)
                    {
                        // async void: an escaped exception would crash the app. Log it (secrets masked) and carry on.
                        ErrorLog.Write("Startup failed", ex);
                    }
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static Task<PlayerService>? _playerStart;

    /// <summary>
    /// Starts loading libmpv and creating the player on a pool thread while Avalonia is still initialising (about half a
    /// second of start-up that only needs the CPU and the disk). <see cref="PlayerService"/> has no thread affinity: its
    /// worker thread is its own, and the render context (which does) is created later, on the UI thread, as before.
    /// </summary>
    internal static void BeginPlayerCreation()
    {
        _playerStart = Task.Run(() => new PlayerService(PlayerOptions()));
    }

    /// <summary>Settings → Playback (D10: read once, at start-up), with the spike's overrides on top.</summary>
    private static Dictionary<string, string> PlayerOptions()
    {
        var paths = AppPaths.ForCurrentProcess();
        Directory.CreateDirectory(paths.ShaderCache); // pool thread, before mpv_initialize; mpv writes compiled shaders here
        var options = new Dictionary<string, string>(ProfileStore.ReadPlaybackSettings(paths).MpvOverrides(paths.ShaderCache));
        foreach (var (name, value) in Spike?.MpvOverrides() ?? new Dictionary<string, string>()) // IReadOnlyDictionary<string, string>
        {
            options[name] = value;
        }

        return options;
    }

    /// <summary>Waits for <see cref="BeginPlayerCreation"/> (or creates the player now); a failure surfaces here, as before.</summary>
    private static PlayerService JoinPlayerCreation()
    {
        var start = _playerStart ?? Task.Run(() => new PlayerService(PlayerOptions()));
        _playerStart = null;
        return start.GetAwaiter().GetResult();
    }

    private static readonly TimeSpan TrimDiskDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A last line of defence, with every message masked: an exception that reaches the UI thread's dispatcher, or a task
    /// nobody awaited, is logged instead of ending the app mid-playback. Commands catch their own failures first.
    /// </summary>
    private static void InstallCrashBackstops(AppPaths paths)
    {
        ErrorLog.Initialize(paths.Logs);
        Zapline.Core.Storage.BackgroundFailures.Sink = ErrorLog.Write;
        Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            ErrorLog.Write("UI thread", e.Exception);
            e.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            ErrorLog.Write("Unobserved task", e.Exception);
            e.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                ErrorLog.Write("Unhandled", ex); // the runtime still ends the process: this only leaves a trace
            }
        };
    }

    /// <summary>
    /// The client the catalog sync uses: the same user agent, decompression and connect timeout as <see cref="CreateHttpClient"/>,
    /// but its own <see cref="SocketsHttpHandler"/>, allowing the sync's parallel category requests plus two spare connections
    /// (the login probe and the account's M3U export), so a busy sync cannot starve the logo cache of connections.
    /// </summary>
    internal static HttpClient CreateCatalogHttpClient() => CreateHttpClient(CatalogMaxConnections);

    /// <summary>The sync's parallel category requests, plus the login probe and the M3U export.</summary>
    internal static int CatalogMaxConnections => new XtreamSyncOptions().Concurrency + 2;

    /// <summary>
    /// One client for logos (and the wizard's login check); each caller applies its own timeouts. The default User-Agent is "Zapline/version":
    /// sites such as Wikimedia refuse requests that send none. A request that sets its own User-Agent (sources do) wins.
    /// </summary>
    internal static HttpClient CreateHttpClient(int maxConnectionsPerServer = 8)
    {
        var http = new HttpClient(CreateHandler(maxConnectionsPerServer))
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        http.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue("Zapline", AppVersion()));
        return http;
    }

    internal static SocketsHttpHandler CreateHandler(int maxConnectionsPerServer) => new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(15),
        MaxConnectionsPerServer = maxConnectionsPerServer,
    };

    private static string AppVersion()
    {
        var info = typeof(App).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        var version = info?.Split('+')[0] ?? typeof(App).Assembly.GetName().Version?.ToString(3);
        return string.IsNullOrWhiteSpace(version) ? "0" : version;
    }
}
