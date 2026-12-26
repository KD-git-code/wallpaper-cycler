using System.Diagnostics;
using System.IO;
using System.Windows;
using WallpaperCycle.Services;
using WallpaperCycle.Views;
using Application = System.Windows.Application;
using FormsApplication = System.Windows.Forms.Application;
using MessageBox = System.Windows.MessageBox;

namespace WallpaperCycle;

public partial class App : Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private TrayService? _tray;
    private WallpaperScheduler? _scheduler;
    private GlobalHotkeyService? _hotkeys;
    private IpcServer? _ipcServer;
    private SettingsWindow? _settingsWindow;
    private GalleryWindow? _galleryWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        FormsApplication.EnableVisualStyles();
        FormsApplication.SetCompatibleTextRenderingDefault(false);

        _mutex = new Mutex(true, @"Local\WallpaperCycle.SingleInstance", out bool created);
        _ownsMutex = created;
        if (!created)
        {
            if (e.Args.Length > 0 && IpcService.TrySendToRunningInstance(e.Args, out var resp))
            {
                Console.WriteLine(resp);
                Logger.Info($"IPC forwarded '{string.Join(' ', e.Args)}' -> {resp}");
                Shutdown();
                return;
            }

            MessageBox.Show(
                "WallpaperCycle is already running. Use the tray icon near the clock.",
                "WallpaperCycle",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            Logger.Error("Unhandled UI exception", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                Logger.Error("Unhandled domain exception", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Logger.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        try
        {
            var settings = SettingsStore.Load();
            var library = new WallpaperLibrary(settings);
            var wallpaper = new DesktopWallpaperService();
            var fullscreen = new FullscreenDetector();
            var transition = new TransitionController(wallpaper);
            _scheduler = new WallpaperScheduler(settings, library, wallpaper, fullscreen, transition);

            _tray = new TrayService();
            _tray.OpenSettingsRequested += ShowSettings;
            _tray.GalleryRequested += ShowGallery;
            _tray.NextRequested += () => _ = _scheduler.ChangeNowAsync();
            _tray.PreviousRequested += () => _ = _scheduler.PreviousAsync();
            _tray.PauseToggled += paused => _scheduler.SetUserPaused(paused);
            _tray.PinToggled += pinned => _scheduler.SetPinned(pinned);
            _tray.CheckUpdatesRequested += () => _ = CheckForUpdatesAsync();
            _tray.ExitRequested += () => Shutdown();

            _hotkeys = new GlobalHotkeyService(Dispatcher, settings.GlobalHotkeysEnabled);
            _hotkeys.ChangeRequested += () => _ = _scheduler.ChangeNowAsync();
            _hotkeys.PinToggleRequested += () => _scheduler.TogglePinned();
            _hotkeys.HaltToggleRequested += () => _scheduler.ToggleUserPaused();
            _hotkeys.GalleryRequested += ShowGallery;

            _ipcServer = new IpcServer(HandleIpcCommandAsync);
            _ipcServer.Start();

            _scheduler.StatusChanged += status => Dispatcher.Invoke(() =>
            {
                if (_hotkeys is not null)
                    _hotkeys.Enabled = _scheduler.Settings.GlobalHotkeysEnabled;
                _tray.UpdateStatus(status);
                _settingsWindow?.UpdateStatus(status);
            });
            _scheduler.Start();

            if (e.Args.Length > 0)
            {
                var cmd = IpcService.ParseArgs(e.Args);
                if (cmd is not null)
                    Dispatcher.BeginInvoke(() => _ = HandleIpcCommandAsync(cmd));
            }

            Logger.Info("WallpaperCycle started.");
        }
        catch (Exception ex)
        {
            Logger.Error("Startup failed", ex);
            MessageBox.Show(
                "WallpaperCycle failed to start:\n\n" + ex.Message,
                "WallpaperCycle",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown();
        }
    }

    private Task<string> HandleIpcCommandAsync(IpcCommand command)
    {
        if (_scheduler is null)
            return Task.FromResult("ERROR: Scheduler not ready");

        return Dispatcher.InvokeAsync(() =>
        {
            var settings = _scheduler.Settings;
            TransitionOptions? optionsOverride = (command.Transition is not null || command.Origin is not null)
                ? new TransitionOptions(
                    command.Transition ?? settings.TransitionType,
                    command.Origin ?? settings.TransitionOrigin,
                    settings.WipeAngleDegrees)
                : null;

            switch (command.Action.ToLowerInvariant())
            {
                case "next":
                    _ = _scheduler.ChangeNowAsync(optionsOverride, command.DurationMs);
                    return "OK: changing wallpaper";

                case "prev":
                    _ = _scheduler.PreviousAsync();
                    return "OK: previous wallpaper";

                case "pin":
                    _scheduler.SetPinned(true);
                    return "OK: pinned";

                case "unpin":
                    _scheduler.SetPinned(false);
                    return "OK: unpinned";

                case "pause":
                    _scheduler.SetUserPaused(true);
                    return "OK: paused";

                case "resume":
                    _scheduler.SetUserPaused(false);
                    return "OK: resumed";

                case "gallery":
                    ShowGallery();
                    return "OK: gallery opened";

                case "status":
                    var current = settings.LastWallpaperPath ?? "none";
                    return $"paused={_scheduler.IsUserPaused}; pinned={settings.IsPinned}; wallpaper={current}; count={_scheduler.Library.Count}";

                case "set":
                    if (string.IsNullOrWhiteSpace(command.Path) || !File.Exists(command.Path))
                        return $"ERROR: File not found: {command.Path}";
                    _ = _scheduler.ChangeToAsync(command.Path, optionsOverride, command.DurationMs);
                    return $"OK: applying {command.Path}";

                default:
                    return $"ERROR: Unknown action '{command.Action}'";
            }
        }).Task;
    }

    private void ShowSettings()
    {
        if (_scheduler is null)
            return;

        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_scheduler);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private void ShowGallery()
    {
        if (_scheduler is null)
            return;

        if (_galleryWindow is { IsVisible: true })
        {
            _galleryWindow.Activate();
            return;
        }

        _galleryWindow = new GalleryWindow(_scheduler);
        _galleryWindow.Closed += (_, _) => _galleryWindow = null;
        _galleryWindow.Show();
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            var info = await UpdateChecker.CheckForUpdateAsync().ConfigureAwait(true);
            if (info is null)
            {
                MessageBox.Show(
                    "You are running the latest version of WallpaperCycle.",
                    "WallpaperCycle Updates",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            if (!string.IsNullOrWhiteSpace(info.InstallerUrl))
            {
                var prompt = $"A new version ({info.TagName}) is available.\n\nDownload and install it now?";
                var choice = MessageBox.Show(
                    prompt,
                    "WallpaperCycle Update Available",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (choice == MessageBoxResult.Yes)
                {
                    await UpdateChecker.DownloadAndInstallAsync(info).ConfigureAwait(true);
                }
            }
            else if (!string.IsNullOrWhiteSpace(info.ReleaseUrl))
            {
                var prompt = $"A new version ({info.TagName}) is available.\n\nOpen the release page in your browser?";
                var choice = MessageBox.Show(
                    prompt,
                    "WallpaperCycle Update Available",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information);

                if (choice == MessageBoxResult.Yes)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = info.ReleaseUrl,
                        UseShellExecute = true
                    });
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Update installation failed", ex);
            MessageBox.Show(
                "Could not complete the update:\n\n" + ex.Message,
                "WallpaperCycle Updates",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _ipcServer?.Dispose();
        _hotkeys?.Dispose();
        _scheduler?.Dispose();
        _tray?.Dispose();
        if (_ownsMutex && _mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // Mutex was not owned by the exiting thread.
            }
        }
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
