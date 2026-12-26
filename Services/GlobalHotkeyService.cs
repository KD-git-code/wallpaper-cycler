using System.Runtime.InteropServices;
using System.Windows.Threading;
using WallpaperCycle.Native;

namespace WallpaperCycle.Services;

internal sealed class GlobalHotkeyService : IDisposable
{
    private const uint VK_LMENU = 0xA4;
    private const uint VK_RMENU = 0xA5;
    private const uint VK_W = 0x57;
    private const uint VK_C = 0x43;
    private const uint VK_P = 0x50;
    private const uint VK_H = 0x48;
    private const uint VK_G = 0x47;

    private readonly Dispatcher _dispatcher;
    private readonly NativeMethods.LowLevelKeyboardProc _proc;
    private IntPtr _hookHandle;
    private bool _enabled = true;
    private bool _altDown;
    private bool _wDown;
    private bool _chordActive;
    private bool _disposed;

    public GlobalHotkeyService(Dispatcher dispatcher, bool enabled = true)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _enabled = enabled;
        _proc = HookCallback;

        var hMod = NativeMethods.GetModuleHandle(null);
        _hookHandle = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _proc, hMod, 0);
        if (_hookHandle == IntPtr.Zero)
        {
            Logger.Warn($"Failed to install global keyboard hook (Win32 error {Marshal.GetLastWin32Error()}).");
        }
    }

    public event Action? ChangeRequested;
    public event Action? PinToggleRequested;
    public event Action? HaltToggleRequested;
    public event Action? GalleryRequested;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            if (!value)
            {
                _altDown = false;
                _wDown = false;
                _chordActive = false;
            }
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _enabled)
        {
            var msg = wParam.ToInt32();
            var isKeyDown = msg is NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN;
            var isKeyUp = msg is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                var hookStruct = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                var vk = hookStruct.vkCode;

                if (vk is VK_LMENU or VK_RMENU)
                {
                    if (isKeyDown)
                    {
                        _altDown = true;
                    }
                    else
                    {
                        _altDown = false;
                        _chordActive = false;
                    }
                }
                else if (vk == VK_W)
                {
                    if (isKeyDown)
                    {
                        _wDown = true;
                        if (_altDown)
                        {
                            _chordActive = true;
                            return new IntPtr(1);
                        }
                    }
                    else
                    {
                        _wDown = false;
                        if (_chordActive)
                        {
                            _chordActive = false;
                            return new IntPtr(1);
                        }
                    }
                }
                else if (_chordActive && _altDown && _wDown && isKeyDown)
                {
                    Action? action = vk switch
                    {
                        VK_C => ChangeRequested,
                        VK_P => PinToggleRequested,
                        VK_H => HaltToggleRequested,
                        VK_G => GalleryRequested,
                        _ => null
                    };

                    if (action is not null)
                    {
                        _dispatcher.BeginInvoke(action);
                        return new IntPtr(1);
                    }
                }
            }
        }

        return NativeMethods.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_hookHandle != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }
}
