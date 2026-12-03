using System.IO;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Platform.Wine;
using Fischless.GameCapture;
using Fischless.GameCapture.MacOS;
using Vanara.PInvoke;

namespace YaaglProbe;

/// <summary>在真正的 Windows 运行器上检查与配套程序无关的原有行为。</summary>
internal static class WindowsDefaults
{
    /// <summary>验证配置兼容性和通过设备上下文报告的主屏幕物理尺寸。</summary>
    internal static void Verify()
    {
        if (!OperatingSystem.IsWindows() || WinePlatformAddon.IsRunningOnWine || MacWindowCapture.IsAvailable
            || new AllConfig().CaptureMode != nameof(CaptureModes.BitBlt))
            throw new InvalidDataException("The ordinary Windows environment did not select BitBlt.");
        foreach (CaptureModes mode in Enum.GetValues<CaptureModes>())
        {
            CaptureModes expected = mode == CaptureModes.MacWindow ? CaptureModes.BitBlt : mode;
            if (mode.ToString().ToCaptureMode() != expected || ((int)mode).ToString().ToCaptureMode() != expected)
                throw new InvalidDataException($"Incorrect saved name or numeric value mapping for {mode}.");
        }
        Console.WriteLine("PASS native BitBlt default, five saved Windows capture modes and MacWindow fallback, by name and by value.");
        var device = User32.GetDC(IntPtr.Zero);
        try
        {
            var width = Gdi32.GetDeviceCaps(device, Gdi32.DeviceCap.HORZRES);
            var height = Gdi32.GetDeviceCaps(device, Gdi32.DeviceCap.VERTRES);
            var bounds = PrimaryScreen.WorkingArea;
            if (width <= 0 || height <= 0 || bounds.Width != width || bounds.Height != height)
                throw new InvalidDataException($"Native GDI screen {width}x{height}, product screen {bounds}.");
            Console.WriteLine($"PASS native absolute input geometry matches primary GDI screen {width}x{height}.");
        }
        finally { User32.ReleaseDC(IntPtr.Zero, device); }
    }
}
