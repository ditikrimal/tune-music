using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using Tune.App.Audio;
using Tune.App.Mini;
using Tune.App.Platform;
using Tune.App.Shell;
using Tune.App.ViewModels;
using Tune.Core.Feed;
using Tune.Core.Library;
using Tune.Core.Playback;
using Tune.Core.SponsorBlock;
using Tune.Core.Streams;
using Tune.Core.Util;
using Tune.Core.YtMusic;

namespace Tune.App;

public partial class App : Application
{
    // TUNE_PROFILE=name (testing): a separate copy with its own data folder that runs beside the everyday one
    private static readonly string? Profile = Environment.GetEnvironmentVariable("TUNE_PROFILE") is { Length: > 0 } p ? p : null;
    private static readonly string MutexName = "Tune.SingleInstance" + (Profile is null ? "" : "." + Profile);
    private static readonly string ActivateEventName = "Tune.Activate" + (Profile is null ? "" : "." + Profile);

    private static bool _quitting;
    public static bool IsQuitting => _quitting;
    private Mutex? _mutex;
    private EventWaitHandle? _activate;
    private MpvPlayer? _player;
    private Tune.Core.Offline.ConnectivityMonitor? _network;
    private Tune.Core.Offline.DownloadManager? _downloads;
    private static volatile PythonWorkerBackend? _worker;

    /// <summary>Shown in Settings → About.</summary>
    public static string ResolverStatus { get; private set; } = "Standard (yt-dlp.exe)";

    public static void SetMiniStyle(Tune.App.Mini.WidgetStyle style)
    {
        ShowMini();
        _mini?.ApplyStyle(style);
    }

    public static Tune.App.Mini.WidgetStyle MiniStyle =>
        Enum.TryParse<Tune.App.Mini.WidgetStyle>(Services.Library.GetSetting("mini.style"), out var s) ? s : Tune.App.Mini.WidgetStyle.Compact;

    private static string? _python;

    /// <summary>
    /// YouTube links only work from the IP that fetched them. Fetch one link with the worker and try it from
    /// Tune's own route (the same one mpv uses); if it's refused (e.g. by a VPN rule), the worker is unusable.
    /// </summary>
    private static async Task<bool> WorkerLinksPlayHereAsync(PythonWorkerBackend worker)
    {
        try
        {
            var s = await worker.ExtractAsync("oyr9_tu_F2U", CancellationToken.None);
            var wait = DateTimeOffset.FromUnixTimeSeconds(s.AvailableAtUnix) - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait + TimeSpan.FromSeconds(1));
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var req = new HttpRequestMessage(HttpMethod.Get, s.Url);
            req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 1023);
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            Log.Info($"fast resolver link check: HTTP {(int)resp.StatusCode}");
            return resp.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or StreamResolveException)
        {
            Log.Warn("fast resolver link check failed", e);
            return false;
        }
    }

    /// <summary>Installs Tune's private yt-dlp Python package if needed and starts the resolver worker.</summary>
    private static async Task StartWorkerAsync(ToolManager tools, string dataDir, bool restart = false)
    {
        if (_python is null) return;
        try
        {
            if (!await tools.EnsurePyLibAsync(_python, update: false)) return;
            var py = tools.PreparePrivatePython(_python);
            var fresh = new PythonWorkerBackend(py.Exe, tools.PyLibDir, tools.DenoPath, Path.Combine(dataDir, "worker"), pythonHome: py.Home);
            var version = await fresh.StartAsync();
            if (!await WorkerLinksPlayHereAsync(fresh))
            {
                Log.Warn("fast resolver's links are refused from Tune's network route; staying on yt-dlp.exe");
                fresh.Dispose();
                return;
            }
            var old = _worker;
            _worker = fresh;
            if (restart) old?.Dispose();
            Log.Info($"fast resolver ready (yt-dlp {version})");
            ResolverStatus = $"Fast (yt-dlp {version}, songs prepared ahead)";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn("fast resolver unavailable; using yt-dlp.exe", e);
        }
    }
    private MediaControls? _media;
    private LibraryStore? _library;

    public static AppServices Services { get; private set; } = null!;
    public static ShellViewModel Shell { get; private set; } = null!;
    public static MainWindow? MainWin { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // GPU rendering (default) — software rendering saved ~50 MB but made scrolling choppy.
        SmoothScroll.Register();

        // started by the updater: let the old copy quit first, so this one takes over the single-instance lock
        AppUpdater.WaitForPrevious(e.Args);
        _mutex = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // second launch: bring the running instance forward and leave
            try { EventWaitHandle.OpenExisting(ActivateEventName).Set(); } catch (WaitHandleCannotBeOpenedException) { }
            Shutdown();
            return;
        }

        var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Profile is null ? "Tune" : "Tune-" + Profile);
        Directory.CreateDirectory(dataDir);
        Log.Init(Path.Combine(dataDir, "logs", "tune.log"));
        Log.Info("Tune starting");
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("Unhandled UI exception", args.Exception);
            args.Handled = true;
        };

        var http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false, // the YouTube Music sign-in sends its own cookies; nothing else should stick
        }) { Timeout = TimeSpan.FromSeconds(30) };
        // tool downloads can take many minutes on slow links: no overall timeout
        var toolsHttp = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };

        _library = new LibraryStore(Path.Combine(dataDir, "tune.db"));
        var clock = new SystemClock();
        var runner = new ProcessRunner();
        var innerTube = new InnerTubeClient(http);
        var api = new YtMusicApi(innerTube);
        // YouTube Music sign-in (optional): your Home, radios and up-next; plays are reported back to YouTube
        var ytAccount = new YtAccount(innerTube, new YtSessionFile(Path.Combine(dataDir, "yt-session.dat")));
        var lyricsHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        lyricsHttp.DefaultRequestHeaders.UserAgent.ParseAdd("Tune/1.0");
        var lyrics = new Tune.Core.Lyrics.LyricsService(innerTube, new Tune.Core.Lyrics.LrcLibClient(lyricsHttp),
            () => _library!.GetSetting("lyrics.synced") != "0");
        var tools = new ToolManager(Path.Combine(dataDir, "tools"), toolsHttp, runner, _library, clock, ToolManifest.Load());
        // fast path: one long-lived Python worker with yt-dlp loaded; yt-dlp.exe per song is the fallback
        _python = ToolManager.FindPython(Environment.GetEnvironmentVariable("PATH"), File.Exists);
        var exe = new YtDlpExeBackend(tools, runner);
        // signed out first; on "confirm you're not a bot" the YouTube Music sign-in looks the song up (Metrolist's order)
        var ytBlock = new YouTubeBlock(clock);
        var backend = new BotCheckGuard(new FallbackBackend(() => _worker, exe), exe.ExtractAsync,
            () => ytAccount.Session, ytAccount.Refresh, ytBlock, Path.Combine(dataDir, "tmp"), clock);
        var resolver = new StreamResolver(backend, clock, store: _library);
        var prefetcher = new StreamPrefetcher(resolver, maxConcurrent: 3);
        _player = new MpvPlayer { Normalize = _library.GetSetting("audio.normalize") == "1" };
        var lib = _library;
        var sponsorBlock = new SponsorBlockClient(http, () => lib.GetSetting("sponsorblock.enabled") != "0");

        // offline: a tiny "is YouTube reachable" probe (204, no body), and the downloader
        _network = new Tune.Core.Offline.ConnectivityMonitor(async ct =>
        {
            if (Environment.GetEnvironmentVariable("TUNE_FORCE_OFFLINE") == "1") return false; // testing offline mode without unplugging
            if (!System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable()) return false;
            using var req = new HttpRequestMessage(HttpMethod.Head, "https://www.youtube.com/generate_204");
            using var resp = await http.SendAsync(req, ct);
            return true; // any answer at all means we're online
        });
        var art = new ArtCache(Path.Combine(dataDir, "art"), http);
        Art.Cache = art;
        var downloadHttp = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            { Timeout = TimeSpan.FromMinutes(2) }; // per 4 MB chunk
        _downloads = new Tune.Core.Offline.DownloadManager(_library, resolver, downloadHttp, Path.Combine(dataDir, "downloads"), _network, clock,
            async (track, target, ct) =>
            {
                // keep a big copy of the cover next to the song: the art cache may be trimmed
                if (await art.GetFileAsync(track.ThumbnailUrl, 544) is not { } cached) return null;
                File.Copy(cached, target, overwrite: true);
                return target;
            });
        art.LocalFallback = _downloads.ArtFor;
        _downloads.Paused = () => ytBlock.Active; // don't keep knocking while YouTube is suspicious
        _downloads.Gap = () => TimeSpan.FromSeconds(4 + Random.Shared.NextDouble() * 5);
        art.IsOffline = () => !_network.IsOnline;
        // streaming cache: songs played online are kept for offline (downloads are separate and never touched)
        var downloads = _downloads;
        _cache = new Tune.Core.Offline.AudioCache(_library, resolver, downloadHttp, Path.Combine(dataDir, "cache", "audio"), _network,
            downloads.IsDownloaded);
        _downloads.FromCache = _cache.LocalPath; // downloading a song you've streamed copies it instead of fetching it again
        var offline = new Tune.Core.Offline.OfflineLibrary(_downloads, _cache, _library);
        var smart = new Tune.Core.Offline.SmartDownloads(_library, api, _downloads, clock);
        // recommendations: YouTube Music's per-song radios, vibe chips and Related, cached, steered by the session
        var vibe = new VibeEngine(_library, new Signals(_library, api, clock), clock);
        var playback = new PlaybackService(new PlayQueue(), resolver, _player, _library, sponsorBlock, api,
            ct => tools.UpdateYtDlpIfDueAsync(force: true, ct), clock, offline, vibe);
        Task.Run(art.Trim);
        playback.Played += (track, heard, length) =>
        {
            if (ytAccount.IsSignedIn) _ = Task.Run(() => ytAccount.ReportPlayAsync(track.VideoId, heard, length));
        };

        var updater = new AppUpdater(toolsHttp, dataDir);
        _account = LoadSyncConfig() is { } syncConfig
            ? new Tune.Core.Sync.AccountSync(_library, new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, syncConfig)
            : null;
        Services = new AppServices(_library, api, playback, new FeedBuilder(_library, api, clock, vibe), tools, art, clock, dataDir, prefetcher, lyrics,
            _downloads, _network, _cache, offline, smart, updater, _account, new MoodsCatalog(api, _library, clock), ytAccount);
        _downloads.Start();
        _cache.Start();
        _network.Start();
        AppUpdater.CleanUp();
        ThemeManager.Load(_library);
        Shell = new ShellViewModel(Services, Dispatcher);
        Shell.InitPages();
        MainWin = new MainWindow { DataContext = Shell, Icon = AppIcon.Window };
        MainWin.MiniPlayerRequested += ShrinkToMini;
        // the window-morph overlay is made ahead of time so the first morph doesn't stall
        Dispatcher.BeginInvoke(WindowMorph.Warm, DispatcherPriority.ApplicationIdle);
        Shell.AskPlaylistName = suggested => NameDialog.Ask(MainWin, "New playlist", suggested);
        Shell.AskName = (title, current) => NameDialog.Ask(MainWin, title, current, "Save");
        Shell.Confirm = (title, message, ok) => ConfirmDialog.Ask(MainWin, title, message, ok);
        Shell.GoToCommand.Execute("home");
        // account sync: likes/playlists/history from other devices arrive here
        _library.SyncApplied += () => Dispatcher.BeginInvoke(Shell.OnSyncApplied);
        // downloaded Liked songs / playlists stay downloaded: songs added (here or from another device) follow
        _library.SyncApplied += () => Dispatcher.BeginInvoke(Shell.KeepGroupsSoon);
        _library.LocalChanged += () => Dispatcher.BeginInvoke(Shell.KeepGroupsSoon);
        Shell.KeepGroupsSoon();
        _account?.Start();
        Shell.RefreshAccount();
        ytAccount.Changed += () => Dispatcher.BeginInvoke(Shell.OnYouTubeChanged);
        ytBlock.Started += () => Dispatcher.BeginInvoke(() => Shell.ShowToast(ytAccount.IsSignedIn
            ? "YouTube wants a bot check. Using your YouTube sign-in for now."
            : "YouTube is blocking new songs for now. Sign in to YouTube Music to keep playing."));
        MainWin.Activated += (_, _) => _account?.SyncSoon(); // back in Tune: catch up with the phone
        _tray = new TrayIcon(Shell, ShowMain, ToggleMini, () => _mini?.IsVisible == true, Quit);

        // media keys + Windows media flyout need a window handle; creating it doesn't show the window
        _media = new MediaControls(new System.Windows.Interop.WindowInteropHelper(MainWin).EnsureHandle(), playback, Dispatcher);

        var startHidden = e.Args.Contains("--minimized");
        if (!startHidden) MainWin.Show();
        if (_library.GetSetting("mini.visible") == "1" || startHidden) ShowMini();
        _ = Shell.EnsureToolsAsync().ContinueWith(_ => StartWorkerAsync(tools, dataDir), TaskScheduler.Default);
        // Tune runs for weeks from the tray: check for a newer yt-dlp hourly (it only updates once a day)
        new DispatcherTimer(TimeSpan.FromHours(1), DispatcherPriority.Background,
            (_, _) => Task.Run(async () =>
            {
                await tools.UpdateYtDlpIfDueAsync(force: false);
                if (_python is not null && await tools.UpdatePyLibIfDueAsync(_python))
                    await StartWorkerAsync(tools, dataDir, restart: true); // load the new yt-dlp
            }), Dispatcher).Start();

        // smart downloads: once a day, only on an unmetered connection (checked hourly; first look after 2 minutes)
        var smartTimer = new DispatcherTimer(TimeSpan.FromMinutes(2), DispatcherPriority.Background, (s, args) =>
        {
            ((DispatcherTimer)s!).Interval = TimeSpan.FromHours(1);
            if (smart.Enabled && smart.IsDue && _network.IsOnline && IsUnmetered())
                Task.Run(async () =>
                {
                    try { await smart.RefreshAsync(); }
                    catch (Exception ex) { Log.Warn("Smart downloads failed", ex); }
                });
        }, Dispatcher);
        smartTimer.Start();

        // new Tune releases: shortly after start, then every 6 hours (Tune can run for weeks from the tray)
        if (e.Args.Contains("--after-update")) Shell.ShowToast($"Tune is updated to {AppUpdater.Current.ToString(3)}");
        var updateTimer = new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.Background, (s, args) =>
        {
            ((DispatcherTimer)s!).Interval = TimeSpan.FromHours(6);
            _ = Shell.CheckForUpdateAsync(userAsked: false);
        }, Dispatcher);
        updateTimer.Start();

        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        new Thread(() =>
        {
            while (_activate.WaitOne())
                Dispatcher.BeginInvoke(ShowMain);
        }) { IsBackground = true, Name = "single-instance" }.Start();
    }

    private static MiniPlayerWindow? _mini;
    private static TrayIcon? _tray;
    private Tune.Core.Offline.AudioCache? _cache;
    private Tune.Core.Sync.AccountSync? _account;

    /// <summary>The Firebase project baked into the build (TUNE_FIREBASE_CONFIG=path overrides, e.g. for the emulator).</summary>
    private static Tune.Core.Sync.SyncConfig? LoadSyncConfig()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("TUNE_FIREBASE_CONFIG") is { Length: > 0 } path)
                return Tune.Core.Sync.SyncConfig.Parse(File.ReadAllText(path));
            using var s = typeof(App).Assembly.GetManifestResourceStream("firebase.properties");
            return s is null ? null : Tune.Core.Sync.SyncConfig.Parse(new StreamReader(s).ReadToEnd());
        }
        catch (Exception e)
        {
            Log.Warn("Account sync config unreadable", e);
            return null;
        }
    }

    /// <summary>Wi-Fi/Ethernet without a data cap (Windows' "metered connection" setting is respected).</summary>
    private static bool IsUnmetered()
    {
        try
        {
            var profile = global::Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
            if (profile is null) return false;
            var cost = profile.GetConnectionCost();
            return cost.NetworkCostType is global::Windows.Networking.Connectivity.NetworkCostType.Unrestricted or global::Windows.Networking.Connectivity.NetworkCostType.Unknown
                && !cost.Roaming && !cost.OverDataLimit;
        }
        catch (Exception e)
        {
            Log.Warn("Couldn't read the connection cost", e);
            return true;
        }
    }

    public static void ToggleMini()
    {
        if (_mini?.IsVisible == true) HideMini();
        else ShowMini();
    }

    /// <summary>Tune's window shrinks into the mini-player (which takes over; the window hides).</summary>
    public static void ShrinkToMini()
    {
        var main = MainWin;
        if (main is not { IsVisible: true } || main.WindowState == WindowState.Minimized || Shell.NowPlaying.IsFullScreen
            || WindowMorph.Busy || WindowMorph.Snapshot(main) is not { } picture)
        {
            ShowMini();
            main?.Hide();
            SyncUpdates();
            return;
        }
        var from = WindowMorph.ScreenRect(main);
        var area = WindowMorph.MonitorRect(main);
        if (_mini is not null) area.Union(WindowMorph.ScreenRect(_mini));
        WindowMorph.Run(area, from, picture, 8,
            swap: () =>
            {
                // the window is leaving for good: hide it now (before the motion starts) so it stops drawing
                main.Hide();
                ShowMini(invisible: true);
                _mini!.UpdateLayout();
                return new(WindowMorph.ScreenRect(_mini), WindowMorph.Snapshot(_mini), 16, Reveal: () => _mini.Opacity = 1);
            },
            done: SyncUpdates);
    }

    /// <summary>The mini-player grows back into Tune's window (and hides).</summary>
    public static void GrowToMain()
    {
        var main = MainWin;
        if (main is null) return;
        if (_mini is not { IsVisible: true } mini || main.IsVisible || WindowMorph.Busy
            || WindowMorph.Snapshot(mini) is not { } picture)
        {
            ShowMain();
            HideMini();
            return;
        }
        if (main.WindowState == WindowState.Minimized) main.WindowState = WindowState.Normal;
        var area = WindowMorph.MonitorRect(mini);
        area.Union(WindowMorph.ScreenRect(main));
        WindowMorph.Run(area, WindowMorph.ScreenRect(mini), picture, 16,
            swap: () =>
            {
                HideMini();
                WindowMorph.Cloak(main, true);
                main.Show();
                main.UpdateLayout();
                return new(WindowMorph.ScreenRect(main), WindowMorph.Snapshot(main), 8, Reveal: () => WindowMorph.Cloak(main, false));
            },
            done: () =>
            {
                main.Activate();
                SyncUpdates();
            });
    }

    private static void ShowMini() => ShowMini(invisible: false);

    private static void ShowMini(bool invisible)
    {
        if (_mini is null)
        {
            _mini = new MiniPlayerWindow(Services.Library) { DataContext = Shell.Player, Queue = Shell.Queue };
            _mini.ExpandRequested += GrowToMain;
            _mini.LyricsRequested += () => { GrowToMain(); Shell.NowPlaying.IsOpen = true; };
            _mini.HideRequested += HideMini;
        }
        _mini.Topmost = true; // the mini-player's whole point is to float above everything
        Shell.Queue.Watching = true; // the wide style lists what's up next
        Shell.Queue.Refresh();
        _mini.Opacity = invisible ? 0 : 1; // a morph fades it in itself
        _mini.Show();
        Services.Library.SetSetting("mini.visible", "1");
        SyncUpdates();
    }

    private static void HideMini()
    {
        if (_mini is null) return;
        _mini.SavePlacement();
        _mini.Hide();
        Shell.Queue.Watching = false;
        Services.Library.SetSetting("mini.visible", "0");
        SyncUpdates();
    }

    /// <summary>Position ticks only flow to the UI while something visible shows them.</summary>
    public static void SyncUpdates()
    {
        var mainShowing = MainWin is { IsVisible: true } m && m.WindowState != WindowState.Minimized;
        var miniShowing = _mini?.IsVisible == true;
        if (MainWin is not null) MainWin.MiniVisible = miniShowing;
        Shell.Player.UpdatesEnabled = mainShowing || miniShowing;
        if (Shell.Player.UpdatesEnabled) Shell.Player.Refresh();
    }

    /// <summary>Closing the main window only hides it — music keeps playing from the tray.</summary>
    public static void OnMainClosedToTray()
    {
        SyncUpdates();
        if (Services.Library.GetSetting("tray.hinted") == "1") return;
        Services.Library.SetSetting("tray.hinted", "1");
        _tray?.ShowHint("Tune is still playing", "It lives in the tray now. Right-click the icon to quit.");
    }

    public static void ShowMain()
    {
        if (MainWin is null) return;
        MainWin.Show();
        if (MainWin.WindowState == WindowState.Minimized) MainWin.WindowState = WindowState.Normal;
        MainWin.Activate();
        SyncUpdates();
    }

    public static void Quit()
    {
        Log.Info("Tune quitting");
        _mini?.SavePlacement();
        MainWin?.SavePlacement();
        _quitting = true;
        _tray?.Dispose();
        Current.Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Shell?.Player.SaveVolume();
        _account?.Dispose();
        _downloads?.Dispose();
        _cache?.Dispose();
        _network?.Dispose();
        _media?.Dispose();
        _worker?.Dispose();
        _player?.Dispose();
        _library?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
