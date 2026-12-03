using System.IO;
using System.Runtime.InteropServices;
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

    /// <summary>直接检查系统是否为合成目标提供共享 DWM 表面。</summary>
    internal static bool HasSharedSurface(nint window)
    {
        if (window == 0) throw new InvalidOperationException("Synthetic window is absent.");
        bool available = DwmGetDxSharedSurface(window, out var surface, out _, out _, out _, out _);
        int error = Marshal.GetLastWin32Error();
        Console.WriteLine($"Native DwmGetDxSharedSurface: {available}, surface 0x{surface:X}, Win32 {error}.");
        return available && surface != 0;
    }

    /// <summary>为依赖当前线程消息循环的旧版 WGC 帧池创建本机调度队列。</summary>
    internal static void EnsureQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() != null) return;
        Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(new QueueOptions(12, 2, 2), out var queue));
        if (queue == 0) throw new InvalidOperationException("No DispatcherQueueController.");
        // COM 引用由独立测试进程持有，覆盖窗口预览的整个生命周期。
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct QueueOptions(uint Size, int ThreadType, int Apartment);

    [DllImport("CoreMessaging.dll", ExactSpelling = true)]
    private static extern int CreateDispatcherQueueController(QueueOptions options, out nint controller);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DwmGetDxSharedSurface(nint window, out nint surface, out long adapter, out long format,
        out long flags, out long updateId);
}
