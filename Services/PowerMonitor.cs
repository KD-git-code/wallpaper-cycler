using WallpaperCycle.Native;

namespace WallpaperCycle.Services;

internal sealed class PowerMonitor
{
    public bool IsOnBattery()
    {
        return NativeMethods.GetSystemPowerStatus(out var status) && status.ACLineStatus == 0;
    }
}
