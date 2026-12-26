using System.IO;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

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
    private readonly PowerMonitor _power;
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
        TransitionController transition,
        PowerMonitor? power = null)
    {
        _settings = settings;
        _library = library;
        _wallpaper = wallpaper;
        _fullscreen = fullscreen;
        _transition = transition;
        _power = power ?? new PowerMonitor();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Tick();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        SetupWatcher();
    }

    public AppSettings Settings => _settings;
    public WallpaperLibrary Library => _library;
    public bool IsUserPaused => _userPaused;

    public event Action<SchedulerStatus>? StatusChanged;
    public event Action<string?, string, int>? AnimationStarted;

    public void Start()
    {
        if (string.IsNullOrWhiteSpace(_settings.LastWallpaperPath))
            _settings.LastWallpaperPath = _wallpaper.GetCurrentWallpaper();

        if (!string.IsNullOrWhiteSpace(_settings.LastWallpaperPath))
            _library.RecordShown(_settings.LastWallpaperPath);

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

    public void ToggleUserPaused() => SetUserPaused(!_userPaused);

    public void SetPinned(bool pinned)
    {
        _settings.IsPinned = pinned;
        SettingsStore.Save(_settings);
        if (!pinned)
            ScheduleFromNow();
        PushStatus(pinned ? "Pinned" : (_userPaused ? "Paused" : "Running"));
    }

    public void TogglePinned() => SetPinned(!_settings.IsPinned);

    public void SetActiveBucket(string? bucketName)
    {
        _settings.ActiveBucketName = string.IsNullOrWhiteSpace(bucketName) ? null : bucketName;
        SettingsStore.Save(_settings);
        _library.ResetShuffleBag();
        _library.Refresh();
        ScheduleFromNow();
        var label = string.IsNullOrWhiteSpace(_settings.ActiveBucketName)
            ? "All wallpapers"
            : _settings.ActiveBucketName;
        PushStatus($"Collection: {label}");
    }

    public Task ChangeNowAsync() => ChangeNowAsync(force: true, optionsOverride: null, durationOverrideMs: null);

    public Task ChangeNowAsync(TransitionOptions? optionsOverride, int? durationOverrideMs = null)
        => ChangeNowAsync(force: true, optionsOverride: optionsOverride, durationOverrideMs: durationOverrideMs);

    public Task PreviousAsync()
    {
        var prev = _library.PickPrevious(_settings.LastWallpaperPath);
        if (prev is null)
        {
            PushStatus("No previous wallpaper in history");
            return Task.CompletedTask;
        }
        return ApplyPathAsync(prev, force: true, recordHistory: false, optionsOverride: null, durationOverrideMs: null);
    }

    /// <summary>Apply a specific wallpaper via the normal transition pipeline.</summary>
    public Task ChangeToAsync(string path, TransitionOptions? optionsOverride = null, int? durationOverrideMs = null)
        => ApplyPathAsync(path, force: true, recordHistory: true, optionsOverride: optionsOverride, durationOverrideMs: durationOverrideMs);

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

        if (_settings.PauseOnBattery && _power.IsOnBattery())
        {
            PushStatus("Paused — on battery power", fullscreenOverride: false);
            return;
        }

        if (DateTime.UtcNow >= _nextChangeUtc)
            _ = ChangeNowAsync(force: false, optionsOverride: null, durationOverrideMs: null);
        else
            PushStatus("Running", fullscreenOverride: false);
    }

    private async Task ChangeNowAsync(bool force, TransitionOptions? optionsOverride, int? durationOverrideMs)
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

        if (!force && _settings.PauseOnBattery && _power.IsOnBattery())
        {
            PushStatus("Paused — on battery power", fullscreenOverride: false);
            return;
        }

        _library.Refresh();
        if (_library.Count == 0)
        {
            PushStatus("No images found in the wallpaper folder");
            ScheduleFromNow();
            return;
        }

        var screens = Forms.Screen.AllScreens;
        if (_settings.IndependentMonitors && screens.Length > 1)
        {
            await ApplyPerMonitorAsync(screens, force, optionsOverride, durationOverrideMs).ConfigureAwait(true);
            return;
        }

        var next = _library.PickNext(_settings.LastWallpaperPath);
        if (next is null)
        {
            PushStatus("No images found in the wallpaper folder");
            return;
        }

        await ApplyPathAsync(next, force, recordHistory: true, optionsOverride, durationOverrideMs).ConfigureAwait(true);
    }

    private TransitionOptions GetEffectiveOptions(TransitionOptions? optionsOverride)
        => optionsOverride ?? new TransitionOptions(_settings.TransitionType, _settings.TransitionOrigin, _settings.WipeAngleDegrees);

    private int GetEffectiveDurationMs(int? durationOverrideMs)
        => Math.Clamp(durationOverrideMs ?? _settings.AnimationDurationMs, 250, 4000);

    private async Task ApplyPerMonitorAsync(
        Forms.Screen[] screens,
        bool force,
        TransitionOptions? optionsOverride,
        int? durationOverrideMs)
    {
        if (_disposed)
            return;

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

            var oldMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var newMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var chosen = new List<string>(screens.Length);

            var fallbackOld = _settings.LastWallpaperPath;
            if (string.IsNullOrWhiteSpace(fallbackOld) || !File.Exists(fallbackOld))
                fallbackOld = _wallpaper.GetCurrentWallpaper();

            foreach (var screen in screens)
            {
                var device = screen.DeviceName;
                string? oldForScreen = null;
                if (_settings.LastMonitorWallpapers is not null
                    && _settings.LastMonitorWallpapers.TryGetValue(device, out var saved)
                    && !string.IsNullOrWhiteSpace(saved)
                    && File.Exists(saved))
                {
                    oldForScreen = saved;
                }
                else
                {
                    oldForScreen = fallbackOld;
                }

                var nextForScreen = _library.PickNextExcluding(oldForScreen, chosen);
                if (nextForScreen is null || !File.Exists(nextForScreen))
                    continue;

                oldMap[device] = oldForScreen;
                newMap[device] = nextForScreen;
                chosen.Add(nextForScreen);
            }

            if (newMap.Count == 0)
            {
                PushStatus("No images found in the wallpaper folder");
                return;
            }

            var primaryDevice = screens.FirstOrDefault(s => s.Primary)?.DeviceName ?? screens[0].DeviceName;
            if (!newMap.TryGetValue(primaryDevice, out var newPrimary))
                newPrimary = newMap.Values.First();
            oldMap.TryGetValue(primaryDevice, out var oldPrimary);

            var durationMs = GetEffectiveDurationMs(durationOverrideMs);
            var options = GetEffectiveOptions(optionsOverride);

            PushStatus("Animating wallpaper transition", fullscreenOverride: false);

            await _transition.PlayPerMonitorAsync(
                    oldMap,
                    newMap,
                    durationMs,
                    transitionCts.Token,
                    onAnimationStart: () => AnimationStarted?.Invoke(oldPrimary, newPrimary, durationMs),
                    options: options)
                .ConfigureAwait(true);

            if (_disposed || transitionCts.IsCancellationRequested)
                return;

            _settings.LastMonitorWallpapers ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in newMap)
                _settings.LastMonitorWallpapers[kv.Key] = kv.Value;

            _settings.LastWallpaperPath = newPrimary;
            _library.RecordShown(newPrimary);
            SettingsStore.Save(_settings);
            ScheduleFromNow();
            PushStatus(_settings.IsPinned ? "Pinned" : "Running", fullscreenOverride: false);
            Logger.Info("Applied per-monitor wallpapers: " + string.Join(", ", newMap.Select(kv => $"{kv.Key}={kv.Value}")));
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown or interruption by a newer forced transition.
        }
        catch (Exception ex)
        {
            Logger.Error("Per-monitor wallpaper change failed", ex);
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

    private async Task ApplyPathAsync(
        string next,
        bool force,
        bool recordHistory = true,
        TransitionOptions? optionsOverride = null,
        int? durationOverrideMs = null)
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

            var durationMs = GetEffectiveDurationMs(durationOverrideMs);
            var options = GetEffectiveOptions(optionsOverride);

            await _transition.PlayAsync(
                    oldPath,
                    next,
                    durationMs,
                    transitionCts.Token,
                    onAnimationStart: () => AnimationStarted?.Invoke(oldPath, next, durationMs),
                    options: options)
                .ConfigureAwait(true);

            if (_disposed || transitionCts.IsCancellationRequested)
                return;

            _settings.LastWallpaperPath = next;
            if (recordHistory)
                _library.RecordShown(next);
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
