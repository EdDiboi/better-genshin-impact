using System;
using System.Threading;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// Wine 的 GetForegroundWindow 偶尔会在游戏仍在前台时短暂返回 0（没有前台窗口），
/// 单次空读会被当作游戏失去焦点，导致钓鱼、按键宏等直接停止。
/// 这里记住最近一次非零的前台窗口：读到 0 且距离上次非零读取不超过宽限期时，沿用上次的窗口。
/// 读到其他窗口时照常返回，真正切走仍会立即生效；连续空读超过宽限期后也会如实返回 0。
/// 只在 Wine 下生效，Windows 上直接返回 GetForegroundWindow 的结果。
/// </summary>
internal static class WineForegroundGrace
{
    /// <summary>空读时沿用上次前台窗口的最长时间（毫秒）</summary>
    private const long GraceMs = 2000;

    /// <summary>一次非零的前台窗口读取</summary>
    private sealed class Observation
    {
        public readonly nint Handle;
        public long Tick;

        public Observation(nint handle, long tick)
        {
            Handle = handle;
            Tick = tick;
        }
    }

    /// <summary>
    /// 最近一次非零读取。句柄与时间放在同一个对象中整体替换，多线程读取时不会拿到错配的组合
    /// </summary>
    private static Observation? _last;

    /// <summary>
    /// 当前前台窗口句柄。Wine 下单次空读在宽限期内按上次的前台窗口处理
    /// </summary>
    public static nint GetForegroundWindow()
    {
        var foreground = (nint)User32.GetForegroundWindow();
        if (!WinePlatformAddon.IsRunningOnWine)
        {
            return foreground;
        }

        var now = Environment.TickCount64;
        var last = Volatile.Read(ref _last);
        if (foreground != 0)
        {
            if (last != null && last.Handle == foreground)
            {
                Volatile.Write(ref last.Tick, now);
            }
            else
            {
                Volatile.Write(ref _last, new Observation(foreground, now));
            }

            return foreground;
        }

        if (last != null
            && now - Volatile.Read(ref last.Tick) <= GraceMs
            && User32.IsWindow(last.Handle))
        {
            return last.Handle;
        }

        return 0;
    }
}
