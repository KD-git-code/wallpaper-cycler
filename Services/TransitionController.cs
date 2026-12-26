using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using WallpaperCycle.Native;
using Forms = System.Windows.Forms;

namespace WallpaperCycle.Services;

/// <summary>
/// Persistent desktop wallpaper host (swww / Lively style).
/// Keeps one lightweight layered child surface per monitor docked behind SHELLDLL_DefView
/// for the lifetime of the app. Supports Grow, Outer, Wipe, Wave, and Crossfade transitions,
/// configurable origins (including live cursor), and per-monitor independent wallpapers.
/// </summary>
internal sealed class TransitionController : IDisposable
{
    private readonly DesktopWallpaperService _wallpaper;
    private readonly List<MonitorSurface> _surfaces = new();
    private DesktopLayer.Host? _host;
    private IntPtr _winEventHook;
    private NativeMethods.WinEventDelegate? _winEventProc;
    private string? _currentWallpaperPath;
    private string? _pendingSyncPath;
    private bool _disposed;

    public TransitionController(DesktopWallpaperService wallpaper)
    {
        _wallpaper = wallpaper;
    }

    public async Task InitializeAsync(string? initialPath, CancellationToken cancellationToken = default)
    {
        if (_disposed || _surfaces.Count > 0)
            return;

        var monitorSpecs = GetMonitorSpecs();
        if (monitorSpecs.Length == 0)
            return;

        var decoded = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return DecodeSingleForMonitors(monitorSpecs, initialPath, fallbackSolid: true, cancellationToken);
        }, cancellationToken).ConfigureAwait(true);

        if (_disposed || _surfaces.Count > 0)
            return;

        EnsureSurfaces(monitorSpecs, decoded);
        _currentWallpaperPath = initialPath;
        Logger.Info("Persistent desktop host initialized.");
    }

    public Task PlayAsync(
        string? oldPath,
        string newPath,
        int durationMs,
        CancellationToken cancellationToken,
        Action? onAnimationStart = null,
        TransitionOptions? options = null)
    {
        var specs = GetMonitorSpecs();
        var oldMap = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var newMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in specs)
        {
            oldMap[spec.DeviceName] = oldPath;
            newMap[spec.DeviceName] = newPath;
        }
        return PlayPerMonitorAsync(oldMap, newMap, durationMs, cancellationToken, onAnimationStart, options);
    }

    public async Task PlayPerMonitorAsync(
        IReadOnlyDictionary<string, string?> oldPaths,
        IReadOnlyDictionary<string, string> newPaths,
        int durationMs,
        CancellationToken cancellationToken,
        Action? onAnimationStart = null,
        TransitionOptions? options = null)
    {
        if (_disposed)
            return;

        var opts = options ?? TransitionOptions.Default;
        var resolvedType = TransitionCompositor.ResolveType(opts.Type);
        var primaryNewPath = newPaths.Values.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(primaryNewPath))
            return;

        Logger.Info($"Transition start: type={resolvedType} origin={opts.Origin} angle={opts.WipeAngleDegrees:F0} new='{primaryNewPath}' durationMs={durationMs}");

        var monitorSpecs = GetMonitorSpecs();
        if (monitorSpecs.Length == 0)
        {
            _wallpaper.Apply(primaryNewPath);
            return;
        }

        // Capture live cursor screen position right as the transition begins.
        var hasCursor = NativeMethods.GetCursorPos(out var cursorPt);

        var canReuseExisting = SurfacesMatch(monitorSpecs);

        var (oldDecoded, newDecoded) = await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            uint[][]? oldPerMonitor = null;
            uint[][]? newPerMonitor = null;

            if (canReuseExisting)
            {
                newPerMonitor = DecodePerMonitorStrict(monitorSpecs, newPaths, fallbackSolid: false, cancellationToken);
            }
            else
            {
                Parallel.Invoke(
                    () => oldPerMonitor = DecodePerMonitor(monitorSpecs, oldPaths, fallbackSolid: true, cancellationToken),
                    () => newPerMonitor = DecodePerMonitorStrict(monitorSpecs, newPaths, fallbackSolid: false, cancellationToken));
            }

            if (newPerMonitor is null)
                throw new InvalidOperationException("Failed to decode next wallpaper(s).");

            return (oldPerMonitor, newPerMonitor);
        }, cancellationToken).ConfigureAwait(true);

        if (_disposed)
            return;

        cancellationToken.ThrowIfCancellationRequested();

        if (!SurfacesMatch(monitorSpecs))
        {
            oldDecoded ??= await Task.Run(
                () => DecodePerMonitor(monitorSpecs, oldPaths, fallbackSolid: true, cancellationToken),
                cancellationToken).ConfigureAwait(true);

            EnsureSurfaces(monitorSpecs, oldDecoded!);
        }

        var startBuffers = new uint[_surfaces.Count][];
        var origins = new (double X, double Y)[_surfaces.Count];
        for (var i = 0; i < _surfaces.Count; i++)
        {
            var s = _surfaces[i];
            startBuffers[i] = s.SnapshotFramebuffer();
            s.ResetCompositor();

            double? localX = hasCursor ? cursorPt.X - s.Bounds.Left : null;
            double? localY = hasCursor ? cursorPt.Y - s.Bounds.Top : null;
            origins[i] = TransitionCompositor.ResolveOrigin(opts.Origin, s.Bounds.Width, s.Bounds.Height, localX, localY);
        }

        var dwmFlushAvailable = true;
        var timerPeriodActive = false;

        try
        {
            foreach (var s in _surfaces)
                s.Reassert();

            Logger.Info($"Phase B: animation begin ({resolvedType}, persistent host)");
            onAnimationStart?.Invoke();

            var duration = TimeSpan.FromMilliseconds(Math.Max(250, durationMs));
            var animClock = Stopwatch.StartNew();
            var frameCount = 0;

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    foreach (var s in _surfaces)
                        s.SnapshotFramebuffer();
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var t = Math.Clamp(animClock.Elapsed.TotalMilliseconds / duration.TotalMilliseconds, 0.0, 1.0);
                var eased = 1.0 - Math.Pow(1.0 - t, 3.0);

                for (var i = 0; i < _surfaces.Count; i++)
                {
                    var s = _surfaces[i];
                    s.Reassert();
                    s.RenderFrame(
                        startBuffers[i],
                        newDecoded[i],
                        resolvedType,
                        eased,
                        origins[i].X,
                        origins[i].Y,
                        opts.WipeAngleDegrees);
                }

                frameCount++;
                if (frameCount == 1 || frameCount % 30 == 0 || t >= 1.0)
                    Logger.Info($"Frame {frameCount}: t={t:F3} eased={eased:F3}");

                if (t >= 1.0)
                    break;

                (dwmFlushAvailable, timerPeriodActive) = await WaitVSyncAsync(dwmFlushAvailable, timerPeriodActive, cancellationToken).ConfigureAwait(true);
            }

            for (var i = 0; i < _surfaces.Count; i++)
            {
                _surfaces[i].CommitFinalFrame(newDecoded[i]);
                _surfaces[i].Reassert();
            }

            _currentWallpaperPath = primaryNewPath;
            _pendingSyncPath = primaryNewPath;
            _wallpaper.PrepareSilent(primaryNewPath);

            Logger.Info($"Phase B: animation complete ({frameCount} frames, {resolvedType}); persistent host holding final frame");
        }
        finally
        {
            if (timerPeriodActive)
            {
                NativeMethods.timeEndPeriod(1);
            }
        }
    }

    public async void HandleDisplaySettingsChanged()
    {
        if (_disposed)
            return;

        try
        {
            var monitorSpecs = GetMonitorSpecs();
            if (monitorSpecs.Length == 0 || SurfacesMatch(monitorSpecs))
                return;

            Logger.Info("Rebuilding persistent desktop host for updated display settings.");
            var path = _currentWallpaperPath ?? _wallpaper.GetCurrentWallpaper();
            var decoded = await Task.Run(
                () => DecodeSingleForMonitors(monitorSpecs, path, fallbackSolid: true, CancellationToken.None)).ConfigureAwait(true);

            if (_disposed)
                return;

            EnsureSurfaces(monitorSpecs, decoded);
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to rebuild persistent host after display change", ex);
        }
    }

    public void HandleSessionUnlock()
    {
        if (_disposed || _surfaces.Count == 0)
            return;

        if (_host is { } host && !NativeMethods.IsWindow(host.Parent))
        {
            HandleDisplaySettingsChanged();
            return;
        }

        foreach (var s in _surfaces)
        {
            s.Reassert();
            s.Blit();
        }
    }

    public void FlushPendingSync()
    {
        var path = _pendingSyncPath;
        _pendingSyncPath = null;

        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            Logger.Info("Syncing Windows wallpaper on lock/exit: " + path);
            _wallpaper.Apply(path);

            foreach (var s in _surfaces)
            {
                if (s.Reassert())
                    s.Blit();
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Windows wallpaper sync failed", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        FlushPendingSync();
        TeardownSurfaces();
        Logger.Info("Persistent desktop host disposed.");
    }

    private bool SurfacesMatch((string DeviceName, RECT Bounds)[] specs)
    {
        if (_surfaces.Count != specs.Length || _surfaces.Count == 0)
            return false;

        if (_host is { } host && !NativeMethods.IsWindow(host.Parent))
            return false;

        for (var i = 0; i < specs.Length; i++)
        {
            var a = _surfaces[i].Bounds;
            var b = specs[i].Bounds;
            if (a.Left != b.Left || a.Top != b.Top || a.Right != b.Right || a.Bottom != b.Bottom)
                return false;

            if (!NativeMethods.IsWindow(_surfaces[i].Hwnd))
                return false;
        }

        return true;
    }

    private void EnsureSurfaces((string DeviceName, RECT Bounds)[] specs, uint[][] initialPixels)
    {
        TeardownSurfaces();

        _host = DesktopLayer.TryAcquire();
        Logger.Info(_host is null
            ? "Desktop host: unavailable (using bottom fallback)"
            : $"Desktop host: parent=0x{_host.Value.Parent.ToInt64():X} insertAfter=0x{_host.Value.InsertAfter.ToInt64():X}");

        for (var i = 0; i < specs.Length; i++)
        {
            var spec = specs[i];
            Logger.Info($"Persistent surface {spec.DeviceName}: {spec.Bounds.Width}x{spec.Bounds.Height} at ({spec.Bounds.Left},{spec.Bounds.Top})");
            var surface = MonitorSurface.Create(spec.Bounds, initialPixels[i], _host);
            _surfaces.Add(surface);
        }

        InstallWinEventHook();
    }

    private void TeardownSurfaces()
    {
        UninstallWinEventHook();

        foreach (var s in _surfaces)
            s.Dispose();
        _surfaces.Clear();
        _host = null;
    }

    private void InstallWinEventHook()
    {
        UninstallWinEventHook();

        if (_host is not { } host || host.Parent == IntPtr.Zero || host.InsertAfter == IntPtr.Zero)
            return;

        var tid = NativeMethods.GetWindowThreadProcessId(host.Parent, out var pid);
        if (pid == 0 || tid == 0)
            return;

        _winEventProc = OnWinEvent;
        _winEventHook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_CREATE,
            NativeMethods.EVENT_OBJECT_REORDER,
            IntPtr.Zero,
            _winEventProc,
            pid,
            tid,
            NativeMethods.WINEVENT_OUTOFCONTEXT);

        Logger.Info(_winEventHook != IntPtr.Zero
            ? $"Installed WinEvent z-order guard on Progman pid={pid} tid={tid}."
            : "Failed to install WinEvent z-order guard.");
    }

    private void UninstallWinEventHook()
    {
        if (_winEventHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_winEventHook);
            _winEventHook = IntPtr.Zero;
        }
        _winEventProc = null;
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || _surfaces.Count == 0 || idObject != 0)
            return;

        foreach (var s in _surfaces)
        {
            if (s.Reassert())
                s.Blit();
        }
    }

    private static (string DeviceName, RECT Bounds)[] GetMonitorSpecs()
    {
        var screens = Forms.Screen.AllScreens;
        var specs = new (string DeviceName, RECT Bounds)[screens.Length];
        for (var i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            specs[i] = (
                s.DeviceName,
                new RECT
                {
                    Left = s.Bounds.Left,
                    Top = s.Bounds.Top,
                    Right = s.Bounds.Right,
                    Bottom = s.Bounds.Bottom
                });
        }
        return specs;
    }

    private static uint[][] DecodeSingleForMonitors(
        (string DeviceName, RECT Bounds)[] monitorSpecs,
        string? path,
        bool fallbackSolid,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in monitorSpecs)
            map[spec.DeviceName] = path;
        return DecodePerMonitor(monitorSpecs, map, fallbackSolid, cancellationToken);
    }

    private static uint[][] DecodePerMonitor(
        (string DeviceName, RECT Bounds)[] monitorSpecs,
        IReadOnlyDictionary<string, string?> pathsByMonitor,
        bool fallbackSolid,
        CancellationToken cancellationToken)
    {
        var fallbackPath = pathsByMonitor.Values.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
        var keys = new HashSet<(string Path, int W, int H)>();
        var perMonitorKeys = new (string Path, int W, int H)[monitorSpecs.Length];

        for (var i = 0; i < monitorSpecs.Length; i++)
        {
            var spec = monitorSpecs[i];
            pathsByMonitor.TryGetValue(spec.DeviceName, out var p);
            p ??= fallbackPath ?? string.Empty;
            var key = (p, spec.Bounds.Width, spec.Bounds.Height);
            perMonitorKeys[i] = key;
            keys.Add(key);
        }

        var decoded = new ConcurrentDictionary<(string Path, int W, int H), uint[]>();

        Parallel.ForEach(keys, key =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var px = string.IsNullOrWhiteSpace(key.Path)
                ? null
                : ImageLoader.LoadCoverBgra32(key.Path, key.W, key.H);
            if (px is null)
            {
                if (!fallbackSolid)
                    throw new InvalidOperationException("Failed to decode wallpaper: " + key.Path);
                px = ImageLoader.CreateSolidBgra32(key.W, key.H);
            }
            decoded[key] = px;
        });

        var result = new uint[monitorSpecs.Length][];
        for (var i = 0; i < monitorSpecs.Length; i++)
            result[i] = decoded[perMonitorKeys[i]];
        return result;
    }

    private static uint[][] DecodePerMonitorStrict(
        (string DeviceName, RECT Bounds)[] monitorSpecs,
        IReadOnlyDictionary<string, string> pathsByMonitor,
        bool fallbackSolid,
        CancellationToken cancellationToken)
    {
        var nullable = new Dictionary<string, string?>(pathsByMonitor.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in pathsByMonitor)
            nullable[kv.Key] = kv.Value;
        return DecodePerMonitor(monitorSpecs, (IReadOnlyDictionary<string, string?>)nullable, fallbackSolid, cancellationToken);
    }

    private static async Task<(bool dwmFlushAvailable, bool timerPeriodActive)> WaitVSyncAsync(
        bool dwmFlushAvailable,
        bool timerPeriodActive,
        CancellationToken cancellationToken)
    {
        if (dwmFlushAvailable)
        {
            var hr = await Task.Run(NativeMethods.DwmFlush, cancellationToken).ConfigureAwait(true);
            if (hr == 0)
                return (true, timerPeriodActive);

            Logger.Warn($"DwmFlush failed (hr=0x{hr:X8}); falling back to high-res timer.");
            dwmFlushAvailable = false;
        }

        if (!timerPeriodActive)
        {
            NativeMethods.timeBeginPeriod(1);
            timerPeriodActive = true;
        }

        await Task.Delay(16, cancellationToken).ConfigureAwait(true);
        return (false, true);
    }

    private sealed class MonitorSurface : IDisposable
    {
        private const string WindowClassName = "WallpaperCyclePersistentHost";
        private static readonly ConcurrentDictionary<IntPtr, MonitorSurface> ActiveSurfaces = new();
        private static bool _classRegistered;
        private static NativeMethods.WndProc? _wndProcKeepAlive;

        private static void EnsureWindowClass()
        {
            if (_classRegistered)
                return;

            _wndProcKeepAlive = WndProc;

            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
                cbClsExtra = 0,
                cbWndExtra = 0,
                hInstance = NativeMethods.GetModuleHandle(null),
                hIcon = IntPtr.Zero,
                hCursor = IntPtr.Zero,
                hbrBackground = IntPtr.Zero,
                lpszMenuName = null,
                lpszClassName = WindowClassName,
                hIconSm = IntPtr.Zero
            };

            var atom = NativeMethods.RegisterClassEx(ref wc);
            if (atom == 0)
            {
                var err = NativeMethods.GetLastError();
                if (err != 1410)
                    throw new InvalidOperationException("RegisterClassEx failed err=" + err);
            }

            _classRegistered = true;
        }

        private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case NativeMethods.WM_ERASEBKGND:
                    return new IntPtr(1);

                case NativeMethods.WM_NCHITTEST:
                    return new IntPtr(NativeMethods.HTTRANSPARENT);

                case NativeMethods.WM_PAINT:
                    if (ActiveSurfaces.TryGetValue(hWnd, out var surface))
                    {
                        surface.HandlePaint();
                        return IntPtr.Zero;
                    }
                    break;
            }

            return NativeMethods.DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private readonly TransitionCompositor _compositor;
        private readonly DesktopLayer.Host? _host;
        private uint[] _currentPixels;
        private IntPtr _hwnd;
        private readonly IntPtr _screenDc;
        private readonly IntPtr _memDc;
        private readonly IntPtr _dib;
        private readonly IntPtr _bits;
        private readonly IntPtr _oldSelect;
        private bool _disposed;

        private MonitorSurface(
            RECT bounds,
            uint[] initialPixels,
            TransitionCompositor compositor,
            DesktopLayer.Host? host,
            IntPtr hwnd,
            IntPtr screenDc,
            IntPtr memDc,
            IntPtr dib,
            IntPtr bits,
            IntPtr oldSelect)
        {
            Bounds = bounds;
            _currentPixels = initialPixels;
            _compositor = compositor;
            _host = host;
            _hwnd = hwnd;
            _screenDc = screenDc;
            _memDc = memDc;
            _dib = dib;
            _bits = bits;
            _oldSelect = oldSelect;
        }

        public RECT Bounds { get; }
        public IntPtr Hwnd => _hwnd;
        public bool BehindIcons => _host is not null;

        public static MonitorSurface Create(RECT bounds, uint[] initialPixels, DesktopLayer.Host? host)
        {
            var w = bounds.Width;
            var h = bounds.Height;

            EnsureWindowClass();

            var ex = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_NOACTIVATE |
                     NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT;
            var style = NativeMethods.WS_POPUP;

            var hwnd = NativeMethods.CreateWindowEx(
                ex,
                WindowClassName,
                "WallpaperCycleHost",
                style,
                bounds.Left,
                bounds.Top,
                w,
                h,
                IntPtr.Zero,
                IntPtr.Zero,
                NativeMethods.GetModuleHandle(null),
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
                throw new InvalidOperationException("CreateWindowEx failed err=" + NativeMethods.GetLastError());

            var screenDc = IntPtr.Zero;
            var memDc = IntPtr.Zero;
            var dib = IntPtr.Zero;
            var oldSelect = IntPtr.Zero;

            try
            {
                screenDc = NativeMethods.GetDC(IntPtr.Zero);
                memDc = NativeMethods.CreateCompatibleDC(screenDc);

                var bmi = new BITMAPINFO
                {
                    bmiHeader = new BITMAPINFOHEADER
                    {
                        biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                        biWidth = w,
                        biHeight = -h,
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = NativeMethods.BI_RGB
                    }
                };

                dib = NativeMethods.CreateDIBSection(memDc, ref bmi, NativeMethods.DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero || bits == IntPtr.Zero)
                    throw new InvalidOperationException("CreateDIBSection failed.");

                oldSelect = NativeMethods.SelectObject(memDc, dib);

                var compositor = new TransitionCompositor(w, h);
                var surface = new MonitorSurface(bounds, initialPixels, compositor, host, hwnd, screenDc, memDc, dib, bits, oldSelect);

                surface.WritePixelsToDib(initialPixels);
                ActiveSurfaces[hwnd] = surface;

                if (host is { } desktopHost)
                {
                    DesktopLayer.Attach(hwnd, desktopHost, bounds);
                }
                else
                {
                    NativeMethods.SetWindowPos(
                        hwnd,
                        NativeMethods.HWND_BOTTOM,
                        bounds.Left, bounds.Top, w, h,
                        NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW |
                        NativeMethods.SWP_FRAMECHANGED);
                }

                surface.Blit();
                return surface;
            }
            catch
            {
                ActiveSurfaces.TryRemove(hwnd, out _);
                if (oldSelect != IntPtr.Zero && memDc != IntPtr.Zero)
                    NativeMethods.SelectObject(memDc, oldSelect);
                if (dib != IntPtr.Zero)
                    NativeMethods.DeleteObject(dib);
                if (memDc != IntPtr.Zero)
                    NativeMethods.DeleteDC(memDc);
                if (screenDc != IntPtr.Zero)
                    NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
                NativeMethods.DestroyWindow(hwnd);
                throw;
            }
        }

        public void ResetCompositor() => _compositor.Reset();

        public unsafe uint[] SnapshotFramebuffer()
        {
            var total = Bounds.Width * Bounds.Height;
            var snapshot = new uint[total];
            var src = new ReadOnlySpan<uint>((void*)_bits, total);
            src.CopyTo(snapshot);
            _currentPixels = snapshot;
            return snapshot;
        }

        public unsafe void RenderFrame(
            uint[] startPixels,
            uint[] targetPixels,
            TransitionType type,
            double progress,
            double originX,
            double originY,
            double wipeAngleDegrees)
        {
            if (_disposed)
                return;

            var target = new Span<uint>((void*)_bits, Bounds.Width * Bounds.Height);
            _compositor.Render(startPixels, targetPixels, target, type, progress, originX, originY, wipeAngleDegrees);
            Blit();
        }

        public unsafe void CommitFinalFrame(uint[] targetPixels)
        {
            if (_disposed)
                return;

            WritePixelsToDib(targetPixels);
            _currentPixels = targetPixels;
            Blit();
        }

        private unsafe void WritePixelsToDib(uint[] pixels)
        {
            var total = Bounds.Width * Bounds.Height;
            var target = new Span<uint>((void*)_bits, total);
            pixels.AsSpan(0, total).CopyTo(target);
        }

        public unsafe void Blit()
        {
            if (_disposed || _hwnd == IntPtr.Zero)
                return;

            var w = Bounds.Width;
            var h = Bounds.Height;

            if (BehindIcons)
            {
                var wndDc = NativeMethods.GetDC(_hwnd);
                if (wndDc == IntPtr.Zero)
                    return;
                try
                {
                    NativeMethods.BitBlt(wndDc, 0, 0, w, h, _memDc, 0, 0, NativeMethods.SRCCOPY);
                }
                finally
                {
                    NativeMethods.ReleaseDC(_hwnd, wndDc);
                }
            }
            else
            {
                var pptSrc = new POINT(0, 0);
                var blend = new BLENDFUNCTION
                {
                    BlendOp = NativeMethods.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = NativeMethods.AC_SRC_ALPHA
                };
                var size = new SIZE(w, h);
                var pptDst = new POINT(Bounds.Left, Bounds.Top);

                NativeMethods.UpdateLayeredWindow(
                    _hwnd,
                    _screenDc,
                    (IntPtr)(&pptDst),
                    (IntPtr)(&size),
                    _memDc,
                    ref pptSrc,
                    0,
                    ref blend,
                    NativeMethods.ULW_ALPHA);
            }
        }

        private void HandlePaint()
        {
            if (_disposed || _hwnd == IntPtr.Zero)
                return;

            var hdc = NativeMethods.BeginPaint(_hwnd, out var ps);
            try
            {
                if (hdc != IntPtr.Zero && _memDc != IntPtr.Zero)
                {
                    NativeMethods.BitBlt(hdc, 0, 0, Bounds.Width, Bounds.Height, _memDc, 0, 0, NativeMethods.SRCCOPY);
                }
            }
            finally
            {
                NativeMethods.EndPaint(_hwnd, ref ps);
            }
        }

        public bool Reassert()
        {
            if (_disposed || _hwnd == IntPtr.Zero || _host is not { } host)
                return false;

            return DesktopLayer.Reassert(_hwnd, host);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            try
            {
                if (_hwnd != IntPtr.Zero)
                {
                    ActiveSurfaces.TryRemove(_hwnd, out _);
                    NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
                    NativeMethods.DestroyWindow(_hwnd);
                    _hwnd = IntPtr.Zero;
                }

                if (_oldSelect != IntPtr.Zero && _memDc != IntPtr.Zero)
                    NativeMethods.SelectObject(_memDc, _oldSelect);
                if (_dib != IntPtr.Zero)
                    NativeMethods.DeleteObject(_dib);
                if (_memDc != IntPtr.Zero)
                    NativeMethods.DeleteDC(_memDc);
                if (_screenDc != IntPtr.Zero)
                    NativeMethods.ReleaseDC(IntPtr.Zero, _screenDc);
            }
            catch (Exception ex)
            {
                Logger.Error("Persistent surface native dispose failed", ex);
            }
        }
    }
}
