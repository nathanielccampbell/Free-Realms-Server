using System;
using System.Runtime.InteropServices;

namespace Launcher.Helpers;

/// <summary>
/// Whether the player asked the system for less motion. On Windows that is Settings, Accessibility, Visual effects,
/// "Animation effects" (SPI_GETCLIENTAREAANIMATION). Other systems have no one setting to read, so motion stays on.
/// </summary>
public static partial class ReducedMotion
{
    private const uint SpiGetClientAreaAnimation = 0x1042;

    public static bool IsRequested()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            return SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var animate, 0) && !animate;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SystemParametersInfo(uint action, uint param, [MarshalAs(UnmanagedType.Bool)] out bool value, uint winIni);
}
