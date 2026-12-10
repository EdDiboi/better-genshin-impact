using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Fischless.WindowsInput;

/// <summary>
/// Wine 对注入的相对鼠标移动套用旧版指针加速（SPI_GETMOUSE：超过阈值 1 加倍，加速级别 2 时超过阈值 2 再加倍），
/// 并且原始输入（WM_INPUT）收到的也是加速后的位移。Windows 的原始输入不经过加速，游戏按原始输入转动视角，
/// 因此在 Wine 中视角转动会变成两到四倍。启用后，相对移动拆成单轴的若干步，使加速后的总位移等于请求的位移。
/// </summary>
public static class PointerAccelerationCompensation
{
    private const uint SPI_GETMOUSE = 0x0003;

    /// <summary>
    /// 是否补偿系统指针加速。仅应在 Wine 中启用。
    /// </summary>
    public static bool Enabled { get; set; }

    /// <summary>
    /// 按当前的指针加速设置拆分一次相对移动；未启用或未开启加速时原样返回。
    /// </summary>
    public static IEnumerable<(int Dx, int Dy)> Split(int dx, int dy)
    {
        if ((dx == 0 && dy == 0) || !Enabled || !TryGetMouseSettings(out var threshold1, out var threshold2, out var level) || level == 0)
        {
            yield return (dx, dy);
            yield break;
        }

        // 分轴发送，避免一个轴超过阈值时另一个轴也被加倍
        foreach (var step in SplitAxis(dx, threshold1, threshold2, level)) yield return (step, 0);
        foreach (var step in SplitAxis(dy, threshold1, threshold2, level)) yield return (0, step);
    }

    /// <summary>
    /// 将一个轴的位移拆成若干步，使每步加速后的位移之和等于 distance。
    /// </summary>
    internal static IEnumerable<int> SplitAxis(int distance, int threshold1, int threshold2, int level)
    {
        var remaining = distance;
        for (var guard = 0; remaining != 0 && guard < 64; guard++)
        {
            var sign = Math.Sign(remaining);
            var magnitude = Math.Abs(remaining);
            var step = ChooseStep(magnitude, threshold1, threshold2, level);
            if (step == 0)
            {
                // 阈值为 0 时无法得到奇数位移，余下的 1 像素直接发送
                yield return remaining;
                yield break;
            }

            yield return sign * step;
            remaining -= sign * Accelerate(step, threshold1, threshold2, level);
        }
    }

    /// <summary>
    /// 选取加速后不超过剩余位移的最大一步。
    /// </summary>
    private static int ChooseStep(int magnitude, int threshold1, int threshold2, int level)
    {
        foreach (var factor in new[] { 4, 2, 1 })
        {
            var step = magnitude / factor;
            if (step > 0 && Accelerate(step, threshold1, threshold2, level) == step * factor)
                return step;
        }

        // 介于阈值与两倍阈值之间的位移：按阈值逐步发送，这些步不会被加速
        return Math.Min(magnitude, threshold1);
    }

    /// <summary>
    /// 旧版指针加速，与 Wine 对相对移动的处理一致。
    /// </summary>
    internal static int Accelerate(int step, int threshold1, int threshold2, int level)
    {
        var result = step;
        if (level >= 1 && step > threshold1) result *= 2;
        if (level >= 2 && step > threshold2) result *= 2;
        return result;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, int[] values, uint winIni);

    private static bool TryGetMouseSettings(out int threshold1, out int threshold2, out int level)
    {
        var values = new int[3];
        var ok = SystemParametersInfo(SPI_GETMOUSE, 0, values, 0);
        threshold1 = Math.Max(0, values[0]);
        threshold2 = Math.Max(0, values[1]);
        level = values[2];
        return ok;
    }
}
