using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// 显示器配置变化后完整重绘 BetterGI 的窗口。
/// macOS 增删显示器时（显示器唤醒、屏幕共享添加的虚拟显示器等），Wine 可能短暂认为屏幕只有 1024×768，
/// 并把大于屏幕的窗口的绘图表面裁小；屏幕恢复后重建的表面先填成白色，且不要求窗口重绘。
/// WPF 软件渲染只重画内容有变化的区域，窗口的静止部分便一直是白色。
/// WPF 自己的显示器列表在 Wine 下也不会自动刷新，只有字体平滑设置变化的通知会让它重建。
/// </summary>
internal static class MacDisplayRefresh
{
    private const uint WM_SETTINGCHANGE = 0x001A;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const nint SPI_SETFONTSMOOTHING = 0x004B;
    private const uint RDW_INVALIDATE = 0x0001, RDW_ERASE = 0x0004, RDW_ALLCHILDREN = 0x0080, RDW_UPDATENOW = 0x0100, RDW_FRAME = 0x0400;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    private const uint MONITOR_DEFAULTTONULL = 0, MONITOR_DEFAULTTONEAREST = 2;

    /// <summary>显示器配置通常连续变化几次，最后一次变化后再等一会儿才重绘。</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(1.5);

    /// <summary>Wine 更新显示器列表可能比 macOS 的通知晚，稍后再重绘一次。</summary>
    private static readonly TimeSpan SecondPassDelay = TimeSpan.FromSeconds(6);

    private static DispatcherTimer? _settle;
    private static DispatcherTimer? _secondPass;
    private static string _layout = "";
    private static string _firstPassLayout = "";
    private static bool _hooked;

    public static void Register(Application app)
    {
        var dispatcher = app.Dispatcher;
        _layout = DescribeLayout();
        _settle = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = SettleDelay };
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            _firstPassLayout = DescribeLayout();
            Refresh(moveMainWindow: false);
            _secondPass!.Stop();
            _secondPass.Start();
        };
        _secondPass = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = SecondPassDelay };
        _secondPass.Tick += (_, _) =>
        {
            _secondPass.Stop();
            // 只在布局已稳定、且不是 Wine 临时的 1024×768 时才移动主窗口，否则窗口会被移到错误的位置且不会移回
            var layout = DescribeLayout();
            Refresh(moveMainWindow: layout == _firstPassLayout && !layout.StartsWith("0,0 1024x768", StringComparison.Ordinal));
        };

        // Wine 在更新显示器列表失败时不会发送 WM_DISPLAYCHANGE，因此也定时比较屏幕布局
        _ = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) => CheckLayout(), dispatcher);

        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnWindowLoaded), handledEventsToo: true);
    }

    /// <summary>请求在显示器配置稳定后重绘所有窗口；可从任意线程调用。</summary>
    public static void Request(string reason)
    {
        var dispatcher = _settle?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(() =>
        {
            App.GetLogger<App>().LogDebug("显示器配置变化（{Reason}），稍后重绘窗口", reason);
            _settle!.Stop();
            _settle.Start();
        });
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_hooked || sender is not Window window || window != Application.Current?.MainWindow) return;
        if (PresentationSource.FromVisual(window) is not HwndSource source) return;
        _hooked = true;
        source.AddHook((nint _, int msg, nint _, nint _, ref bool _) =>
        {
            if (msg == WM_DISPLAYCHANGE) Request("WM_DISPLAYCHANGE");
            return 0;
        });
    }

    private static void CheckLayout()
    {
        var layout = DescribeLayout();
        if (layout == _layout) return;
        App.GetLogger<App>().LogInformation("Wine 的屏幕布局已变化：{Old} → {New}", _layout, layout);
        _layout = layout;
        Request("屏幕布局变化");
    }

    /// <summary>虚拟屏幕和每个显示器的范围，例如 "0,0 3840x2400 | 0,0 3840x2400"。</summary>
    private static string DescribeLayout()
    {
        var text = new StringBuilder();
        text.Append($"{GetSystemMetrics(76)},{GetSystemMetrics(77)} {GetSystemMetrics(78)}x{GetSystemMetrics(79)}");
        EnumDisplayMonitors(0, 0, (nint _, nint _, ref RECT r, nint _) =>
        {
            text.Append($" | {r.Left},{r.Top} {r.Right - r.Left}x{r.Bottom - r.Top}");
            return true;
        }, 0);
        return text.ToString();
    }

    private static void Refresh(bool moveMainWindow)
    {
        // 只处理界面线程的窗口：重绘会同步发送 WM_PAINT，发给其他线程的窗口可能互相等待
        var thread = GetCurrentThreadId();
        var windows = new List<nint>();
        EnumWindows((hwnd, _) =>
        {
            if (GetWindowThreadProcessId(hwnd, out uint _) == thread && IsWindowVisible(hwnd)) windows.Add(hwnd);
            return true;
        }, 0);

        foreach (var hwnd in windows)
        {
            // WPF 收到字体平滑设置变化时重建显示器列表，并让整个窗口失效
            SendMessageTimeoutW(hwnd, WM_SETTINGCHANGE, SPI_SETFONTSMOOTHING, 0, SMTO_ABORTIFHUNG, 1000, out _);
            RedrawWindow(hwnd, 0, 0, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN | RDW_UPDATENOW);
        }

        App.GetLogger<App>().LogDebug("已重绘 {Count} 个窗口，屏幕布局：{Layout}", windows.Count, DescribeLayout());
        if (moveMainWindow) KeepMainWindowReachable();
    }

    /// <summary>主窗口的标题栏不在任何显示器上时，把它移回最近的显示器。</summary>
    private static void KeepMainWindowReachable()
    {
        if (Application.Current?.MainWindow is not { WindowState: WindowState.Normal } window) return;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == 0 || !GetWindowRect(hwnd, out var rect)) return;

        var titleBar = rect with { Bottom = Math.Min(rect.Bottom, rect.Top + 48) };
        if (MonitorFromRect(ref titleBar, MONITOR_DEFAULTTONULL) != 0) return;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref info)) return;
        var work = info.rcWork;
        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        var left = Math.Max(work.Left, Math.Min(rect.Left, work.Right - width));
        var top = Math.Max(work.Top, Math.Min(rect.Top, work.Bottom - height));
        SetWindowPos(hwnd, 0, left, top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        App.GetLogger<App>().LogInformation("主窗口已不在任何显示器上，已移到 {Left},{Top}", left, top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    private delegate bool MonitorEnumProc(nint monitor, nint dc, ref RECT rect, nint data);

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorEnumProc proc, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, nint lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeoutW(nint hwnd, uint msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll")] private static extern bool RedrawWindow(nint hwnd, nint rect, nint region, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref RECT rect, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
}
