using BetterGenshinImpact.Core.Input;
using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using Microsoft.Extensions.Logging;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using OpenCvSharp;
using static BetterGenshinImpact.Core.Recognition.OpenCv.OpenCvCommonHelper;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing.Handler;

/// <summary>
/// 须弥四叶印
/// </summary>
/// <param name="runtime">本次运行使用的运行环境</param>
public class UpDownGrabLeafHandler(GameRuntime runtime) : IActionHandler
{
    /// <summary>
    /// 本次运行使用的运行环境
    /// </summary>
    private readonly GameRuntime _runtime = runtime;

    private const int InitialVerticalMovement = 1000;
    private const int MovementDirectionChangeInterval = 10;
    private const int TotalCycles = 40;
    private const int DelayBetweenCycles = 100;
    private const int ConsecutiveDetectionsRequired = 2;
    private const int DetectionDelayMs = 150;
    
    public async Task RunAsync(CancellationToken ct, WaypointForTrack? waypointForTrack = null, object? config = null)
    {
        Logger.LogInformation("尝试寻找 {syy}", "四叶印");
        int direction = 1;
        if (!String.IsNullOrEmpty(waypointForTrack?.ActionParams))
        {
            direction = waypointForTrack.ActionParams == "up" ? 1 : -1;
        }
        int verticalMovement = direction * InitialVerticalMovement;
        int remainingCycles = TotalCycles;
        int consecutiveDetections = 0;
        
        while (remainingCycles > 0 && !ct.IsCancellationRequested)
        {
            if (remainingCycles % MovementDirectionChangeInterval == 0)
                verticalMovement = -verticalMovement;
                
            bool currentDetection = DetectLeaf();
            
            if (currentDetection)
            {
                consecutiveDetections++;
                Logger.LogInformation("检测到四叶印 ({current}/{required})", consecutiveDetections, ConsecutiveDetectionsRequired);
                
                if (consecutiveDetections >= ConsecutiveDetectionsRequired)
                {
                    await InteractWithLeaf(ct);
                    return;
                }
                
                await _runtime.Delay(DetectionDelayMs, ct);
            }
            else
            {
                consecutiveDetections = 0;
                InputHub.Foreground.Mouse.MoveMouseBy(0, verticalMovement);
                await _runtime.Delay(DelayBetweenCycles, ct);
                remainingCycles--;
            }
        }
        // 失败后视角回正
        InputHub.Foreground.Mouse.MiddleButtonClick();
        await _runtime.Delay(300, ct);
        Logger.LogError("没有找到四叶印");
    }
    
    private bool DetectLeaf()
    {
        using var captureRegion = _runtime.CaptureToRectArea();
        if (captureRegion.SrcMat.Empty())
            return false;
            
        // 第一组检测点 (原始位置)
        Point[] detectPoints = { new(1500, 1000), new( 1508, 1041), new(1500, 987), new(1500, 1010) };
        // 第二组检测点 (右移120像素)
        Point[] detectPointsShifted1 = { new(1620, 1000), new(1628, 1041), new(1620, 987), new(1620, 1010)};
        // 第二组检测点 (左移104像素)
        Point[] detectPointsShifted2 = { new(1396, 1000), new(1404, 1041), new(1396, 987), new(1396, 1010)};
        
        var lower = new Scalar(245, 245, 245);
        var upper = new Scalar(255, 255, 255);
        if (CheckPointsInRange(captureRegion.SrcMat, detectPoints, lower, upper) ||
            CheckPointsInRange(captureRegion.SrcMat, detectPointsShifted1, lower, upper) ||
            CheckPointsInRange(captureRegion.SrcMat, detectPointsShifted2, lower, upper))
        {
            return true;
        }

        // macOS 截图经过缩放，图标的白色细线会变灰（约 200~245），按白线与暗缝的对比判断
        if (BetterGenshinImpact.Platform.Wine.WinePlatformAddon.IsRunningOnWine)
        {
            return DetectLeafByContrast(captureRegion.SrcMat, 1500) ||
                   DetectLeafByContrast(captureRegion.SrcMat, 1620) ||
                   DetectLeafByContrast(captureRegion.SrcMat, 1396);
        }

        return false;
    }

    /// <summary>
    /// 四叶印图标中线上自上而下依次是：白线(≈987)、暗缝(≈993)、白线(≈1001)、暗缝(≈1006)、白线(≈1011)
    /// </summary>
    private static bool DetectLeafByContrast(Mat mat, int x)
    {
        if (mat.Width < 1920 || mat.Height < 1080 || mat.Channels() < 3)
        {
            return false;
        }

        var bright = Math.Min(MaxWhite(mat, x, 985, 989), Math.Min(MaxWhite(mat, x, 998, 1003), MaxWhite(mat, x, 1009, 1013)));
        if (bright < 190)
        {
            return false;
        }

        var dark = Math.Max(MinLuma(mat, x, 992, 995), MinLuma(mat, x, 1005, 1008));
        return dark <= bright - 50;

        // 区间内“最白”的点：取三个通道的最小值，再在区间内取最大
        static int MaxWhite(Mat m, int px, int y0, int y1)
        {
            var best = 0;
            for (var y = y0; y <= y1; y++)
            {
                var c = m.At<Vec3b>(y, px);
                best = Math.Max(best, Math.Min(c.Item0, Math.Min(c.Item1, c.Item2)));
            }

            return best;
        }

        // 区间内最暗点的亮度
        static int MinLuma(Mat m, int px, int y0, int y1)
        {
            var best = 255;
            for (var y = y0; y <= y1; y++)
            {
                var c = m.At<Vec3b>(y, px);
                best = Math.Min(best, (c.Item0 + c.Item1 + c.Item2) / 3);
            }

            return best;
        }
    }
    
    private async Task InteractWithLeaf(CancellationToken ct)
    {
        Logger.LogInformation("连续检测到 {syy}，开始交互", "四叶印");
        InputHub.Foreground.SimulateAction(GIActions.InteractionInSomeMode);
        await _runtime.Delay(200, ct);
        InputHub.Foreground.Mouse.MiddleButtonClick();
        
        for (int i = 0; i < 20; i++)
        {
            using var screen = _runtime.CaptureToRectArea();
            var isFlying = Bv.GetMotionStatus(screen) == MotionStatus.Fly;
            if (!isFlying)
            {
                // 能按空格起飞说明到终点了
                InputHub.Foreground.SimulateAction(GIActions.Jump);
                await _runtime.Delay(500, ct);
            }
            else
            {
                break;
            }
        }

        await _runtime.Delay(200, ct);
    }
    
}