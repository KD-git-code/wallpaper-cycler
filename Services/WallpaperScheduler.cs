using System.IO;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WallpaperCycle.Services;

internal sealed class SchedulerStatus
{
    public required string Message { get; init; }
    public required bool UserPaused { get; init; }
    public required bool FullscreenPaused { get; init; }
    public required bool IsPinned { get; init; }
    public required DateTime? NextChangeLocal { get; init; }
    public required string? CurrentWallpaper { get; init; }
    public required int WallpaperCount { get; init; }
}

internal sealed class WallpaperScheduler : IDisposable
{
    private readonly AppSettings _settings;
    private readonly WallpaperLibrary _library;
    private readonly DesktopWallpaperService _wallpaper;
    private readonly FullscreenDetector _fullscreen;
    private readonly TransitionController _transition;
    private readonly DispatcherTimer _timer;
    private FileSystemWatcher? _watcher;
    private string? _watchedFolder;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly CancellationTokenSource _shutdownCts = new();
    private CancellationTokenSource? _activeTransitionCts;
    private DateTime _nextChangeUtc;
    private bool _userPaused;
    private bool _disposed;

    public WallpaperScheduler(
        AppSettings settings,
        WallpaperLibrary library,
        DesktopWallpaperService wallpaper,
        FullscreenDetector fullscreen,
        TransitionController transition)
    {
        _settings = settings;
        _library = library;
        _wallpaper = wallpaper;
        _fullscreen = fullscreen;
        _transition = transition;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        SetupWatcher();
    }

    public AppSettings Settings => _settings;
    public WallpaperLibrary Library => _library;

    public event Action<SchedulerStatus>? StatusChanged;
    public event Action<string?, string, int>? AnimationStarted;

    public void Start()
    {
        if (string.IsNullOrWhiteSpace(_settings.LastWallpaperPath))
            _settings.LastWallpaperPath = _wallpaper.GetCurrentWallpaper();

        ScheduleFromNow();
        _timer.Start();
        PushStatus(_settings.IsPinned ? "Pinned" : "Running");
        _ = InitializeHostAsync();
    }

    private async Task InitializeHostAsync()
    {
        try
        {
            await _transition.InitializeAsync(_settings.LastWallpaperPath, _shutdownCts.Token)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown cancellation.
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to initialize persistent desktop host", ex);
        }
    }

    public void ApplySettings()
    {
        SettingsStore.Save(_settings);
        if (!WallpaperLibrary.PathsEqual(_watchedFolder, _settings.WallpaperFolder)
            || (_watcher is null && Directory.Exists(_settings.WallpaperFolder)))
        {
            SetupWatcher();
        }
        _library.Refresh();
        ScheduleFromNow();
        PushStatus("Settings saved");
    }

    public void SetUserPaused(bool paused)
    {
        _userPaused = paused;
        if (!paused)
            ScheduleFromNow();
        PushStatus(paused ? "Paused" : (_settings.IsPinned ? "Pinned" : "Running"));
    }

    public void SetPinned(bool pinned)
    {
        _settings.IsPinned = pinned;
        SettingsStore.Save(_settings);
        if (!pinned)
            ScheduleFromNow();
        PushStatus(pinned ? "Pinned" : (_userPaused ? "Paused" : "Running"));
    }

    public Task ChangeNowAsync() => ChangeNowAsync(force: true);

    /// <summary>Apply a specific wallpaper via the normal transition pipeline.</summary>
    public Task ChangeToAsync(string path) => ApplyPathAsync(path, force: true);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _timer.Stop();
        _shutdownCts.Cancel();
        _activeTransitionCts?.Cancel();
        _transition.Dispose();
        _watcher?.Dispose();
        _watcher = null;
        _runGate.Dispose();
        _shutdownCts.Dispose();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.SessionEnding -= OnSessionEnding;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }

    private void SetupWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
        _watchedFolder = _settings.WallpaperFolder;

        try
        {
            if (!string.IsNullOrWhiteSpace(_settings.WallpaperFolder) && Directory.Exists(_settings.WallpaperFolder))
            {
                _watcher = new FileSystemWatcher(_settings.WallpaperFolder)
                {
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                _watcher.Created += (_, _) => _library.Refresh();
                _watcher.Deleted += (_, _) => _library.Refresh();
                _watcher.Renamed += (_, _) => _library.Refresh();
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Could not watch wallpaper folder", ex);
        }
    }

    private void Tick()
    {
        if (_disposed)
            return;

        if (_userPaused)
        {
            PushStatus("Paused", fullscreenOverride: false);
            return;
        }

        if (_settings.IsPinned)
        {
            PushStatus("Pinned", fullscreenOverride: false);
            return;
        }

        var fullscreenPaused = _settings.PauseOnFullscreen && _fullscreen.IsFullscreenAppRunning();
        if (fullscreenPaused)
        {
            PushStatus("Paused — fullscreen app detected", fullscreenOverride: true);
            return;
        }

        if (DateTime.UtcNow >= _nextChangeUtc)
            _ = ChangeNowAsync(force: false);
        else
            PushStatus("Running", fullscreenOverride: false);
    }

    private async Task ChangeNowAsync(bool force)
    {
        if (_disposed)
            return;

        if (!force && _userPaused)
            return;

        if (!force && _settings.IsPinned)
            return;

        if (!force && _settings.PauseOnFullscreen && _fullscreen.IsFullscreenAppRunning())
        {
            PushStatus("Paused — fullscreen app detected", fullscreenOverride: true);
            return;
        }

        _library.Refresh();
        if (_library.Count == 0)
        {
            PushStatus("No images found in the wallpaper folder");
            ScheduleFromNow();
            return;
        }

        var next = _library.PickNext(_settings.LastWallpaperPath);
        if (next is null)
        {
            PushStatus("No images found in the wallpaper folder");
            return;
        }

        await ApplyPathAsync(next, force).ConfigureAwait(true);
    }

    private async Task ApplyPathAsync(string next, bool force)
    {
        if (_disposed)
            return;

        if (!File.Exists(next))
        {
            PushStatus("Selected image no longer exists");
            return;
        }

        // Manual selection still respects fullscreen unless forced by user action
        if (!force && _settings.PauseOnFullscreen && _fullscreen.IsFullscreenAppRunning())
        {
            PushStatus("Paused — fullscreen app detected", fullscreenOverride: true);
            return;
        }

        if (force)
            _activeTransitionCts?.Cancel();

        bool entered = false;
        try
        {
            if (force)
            {
                await _runGate.WaitAsync(_shutdownCts.Token).ConfigureAwait(true);
                entered = true;
            }
            else
            {
                entered = await _runGate.WaitAsync(0, _shutdownCts.Token).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }

        if (!entered)
            return;

        CancellationTokenSource? transitionCts = null;
        try
        {
            if (_disposed)
                return;

            transitionCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            _activeTransitionCts = transitionCts;

            PushStatus("Animating wallpaper transition", fullscreenOverride: false);
            var oldPath = _settings.LastWallpaperPath;
            if (string.IsNullOrWhiteSpace(oldPath) || !File.Exists(oldPath))
                oldPath = _wallpaper.GetCurrentWallpaper();

            await _transition.PlayAsync(
                    oldPath,
                    next,
                    _settings.AnimationDurationMs,
                    transitionCts.Token,
                    onAnimationStart: () => AnimationStarted?.Invoke(oldPath, next, _settings.AnimationDurationMs))
                .ConfigureAwait(true);

            if (_disposed || transitionCts.IsCancellationRequested)
                return;

            _settings.LastWallpaperPath = next;
            SettingsStore.Save(_settings);
            ScheduleFromNow();
            PushStatus(_settings.IsPinned ? "Pinned" : "Running", fullscreenOverride: false);
            Logger.Info("Applied wallpaper: " + next);
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown or interruption by a newer forced transition.
        }
        catch (Exception ex)
        {
            Logger.Error("Wallpaper change failed", ex);
            if (!_disposed && transitionCts is not { IsCancellationRequested: true })
            {
                ScheduleFromNow();
                PushStatus("Last change failed — see log");
            }
        }
        finally
        {
            if (ReferenceEquals(_activeTransitionCts, transitionCts))
                _activeTransitionCts = null;
            transitionCts?.Dispose();
            try
            {
                _runGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed during shutdown.
            }
        }
    }

    private void ScheduleFromNow()
    {
        _nextChangeUtc = DateTime.UtcNow.AddMinutes(_settings.IntervalMinutes);
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (_disposed)
            return;

        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            _ = _timer.Dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                    _transition.FlushPendingSync();
            });
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            _ = _timer.Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                    return;
                ScheduleFromNow();
                _transition.HandleSessionUnlock();
            });
        }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        if (_disposed)
            return;

        _transition.FlushPendingSync();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Logger.Info("Display settings changed.");
        if (_disposed)
            return;

        _ = _timer.Dispatcher.BeginInvoke(() =>
        {
            if (!_disposed)
                _transition.HandleDisplaySettingsChanged();
        });
    }

    private void PushStatus(string message, bool? fullscreenOverride = null)
    {
        var fullscreen = fullscreenOverride ?? (!_userPaused && !_settings.IsPinned
            && _settings.PauseOnFullscreen && _fullscreen.IsFullscreenAppRunning());
        StatusChanged?.Invoke(new SchedulerStatus
        {
            Message = message,
            UserPaused = _userPaused,
            FullscreenPaused = fullscreen,
            IsPinned = _settings.IsPinned,
            NextChangeLocal = (_userPaused || _settings.IsPinned) ? null : _nextChangeUtc.ToLocalTime(),
            CurrentWallpaper = _settings.LastWallpaperPath,
            WallpaperCount = _library.Count
        });
    }
}
