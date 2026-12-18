using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Fischless.GameCapture.MacOS;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// 修复 macOS 上 Wine 丢失前台窗口的情况。
/// 游戏仍是 macOS 的活动程序时，Wine 偶尔会把前台窗口清空（GetForegroundWindow 返回空），
/// 任务因此一直以“当前获取焦点的窗口不是原神”暂停，而画面上游戏仍在最前，用户无从察觉。
/// 只在游戏确实是 macOS 活动程序时恢复 Win32 前台，不会从用户正在使用的其他程序抢走焦点。
/// </summary>
internal static class MacFocusRepair
{
    /// <summary>检测结果文件放在 BetterGI 自己的 User 目录（每个安装独立），不用共享的 /tmp。</summary>
    private static readonly string StatusWindowsPath = Path.Combine(AppContext.BaseDirectory, "User", ".mac-game-front");

    /// <summary>等待本次检测写出结果的最长时间。</summary>
    private const int ProbeTimeoutMs = 600;

    /// <summary>两次检测之间的最短间隔。</summary>
    private const int ProbeIntervalMs = 1000;

    /// <summary>比较游戏进程与 macOS 当前活动程序的进程号，写入 1（游戏在前）或 0。</summary>
    private const string ProbeScript = MacAppActivation.FindGamePidScript + """
        front=$(/usr/bin/lsappinfo info -only pid "$(/usr/bin/lsappinfo front)" | tr -dc '0-9')
        tmp="$3.$$"
        if [ -n "$front" ] && [ "$front" = "$pid" ]; then echo 1 > "$tmp"; else echo 0 > "$tmp"; fi
        mv -f "$tmp" "$3"
        """;

    private static long _lastProbe;

    /// <summary>
    /// Wine 没有前台窗口、而游戏是 macOS 活动程序时，把游戏窗口设为 Win32 前台。
    /// 每次都现场检测并立即使用结果，避免用户刚切到其他程序时依据过期结论抢回焦点。
    /// </summary>
    /// <returns>是否已恢复游戏窗口为前台</returns>
    public static bool TryRestore(nint gameHwnd)
    {
        if (!MacWindowCapture.IsAvailable || gameHwnd == 0 || !User32.IsWindow(gameHwnd))
        {
            return false;
        }

        // 有前台窗口时（例如 BetterGI 自己的窗口），焦点在用户手中，不做处理
        if ((nint)User32.GetForegroundWindow() != 0)
        {
            return false;
        }

        // 检测脚本是 macOS 程序，只能写本机路径：BetterGI 不在 Z: 盘（映射 macOS 根目录）时无法传递结果
        if (!StatusWindowsPath.StartsWith(@"Z:\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var now = Environment.TickCount64;
        if (now - _lastProbe < ProbeIntervalMs)
        {
            return false;
        }

        _lastProbe = now;
        try
        {
            User32.GetWindowThreadProcessId(gameHwnd, out var processId);
            File.Delete(StatusWindowsPath);
            var statusUnixPath = StatusWindowsPath[2..].Replace('\\', '/');
            if (!MacAppActivation.StartShell(ProbeScript, processId, statusUnixPath))
            {
                return false;
            }

            var gameFront = WaitForProbe();
            File.Delete(StatusWindowsPath);

            // 检测期间用户可能已经切换了窗口，再确认一次 Wine 仍无前台窗口
            if (gameFront != true || (nint)User32.GetForegroundWindow() != 0)
            {
                return false;
            }

            var restored = User32.SetForegroundWindow(gameHwnd);
            Debug.WriteLine($"macOS 游戏在前但 Wine 无前台窗口，恢复游戏窗口：{restored}");
            return restored;
        }
        catch (Exception e)
        {
            Debug.WriteLine($"macOS 前台检测失败：{e.Message}");
            return false;
        }
    }

    /// <summary>等待检测脚本写出结果：true 为游戏在前，false 为其他程序在前，null 为超时或未找到游戏进程。</summary>
    private static bool? WaitForProbe()
    {
        var deadline = Environment.TickCount64 + ProbeTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (File.Exists(StatusWindowsPath))
            {
                return File.ReadAllText(StatusWindowsPath).Trim() == "1";
            }

            Thread.Sleep(20);
        }

        return null;
    }
}
