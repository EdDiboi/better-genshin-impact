using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using Fischless.GameCapture;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>
/// 与运行环境无关的任务公共设施：日志、独立任务锁、对指定截图器取帧。
/// 绑定到某个运行环境的操作（截图、等待、按 1080P 坐标点击）见 <see cref="GameRuntimeExtensions"/>
/// </summary>
public class TaskControl
{
    /// <summary>
    /// 任务公共日志
    /// </summary>
    public static ILogger Logger { get; } = App.GetLogger<TaskControl>();

    /// <summary>
    /// 独立任务锁：同一时刻只允许一个独立任务运行
    /// </summary>
    public static readonly SemaphoreSlim TaskSemaphore = new(1, 1);

    /// <summary>
    /// 失败重试的间隔（毫秒）
    /// </summary>
    private const int CaptureRetryIntervalMilliseconds = 30;

    /// <summary>
    /// macOS 配套截图在窗口几何变化或重建捕获流时会短暂（约 1~2 秒）没有新帧，重试需覆盖这段时间
    /// </summary>
    private const int MacCaptureRetryCount = 100;

    /// <summary>
    /// macOS 配套截图重试的总时长（毫秒）。需覆盖截图器无帧 3 秒后重新连接并送出第一帧的时间；
    /// 读帧超时时单次截图可能耗时数秒，也避免重试拖到数分钟
    /// </summary>
    private const int MacCaptureRetryMaxMilliseconds = 10000;

    /// <summary>
    /// 从指定截图器取一帧，失败时重试 3 次
    /// </summary>
    /// <exception cref="CaptureLostException">多次重试后仍然截图失败</exception>
    public static Mat CaptureGameImage(IGameCapture? gameCapture)
    {
        Exception? lastError = null;
        var image = TryCaptureOnce(gameCapture, ref lastError);
        if (image != null)
        {
            return image;
        }

        Logger.LogWarning("截图失败!");
        // 重试3次。这里只做短暂退避，暂停与焦点检查由调用方的等待负责
        var isMac = gameCapture is Fischless.GameCapture.MacOS.MacWindowCapture;
        var retryCount = isMac ? MacCaptureRetryCount : 3;
        var retryStart = Environment.TickCount64;
        // macOS 按时长重试：截图器在约 3 秒没有新帧后才重新连接，按次数重试会在新连接送出第一帧之前就放弃
        for (var i = 0; isMac || i < retryCount; i++)
        {
            image = TryCaptureOnce(gameCapture, ref lastError);
            if (image != null)
            {
                return image;
            }

            if (isMac && Environment.TickCount64 - retryStart > MacCaptureRetryMaxMilliseconds)
            {
                break;
            }

            Thread.Sleep(CaptureRetryIntervalMilliseconds);
        }

        throw new CaptureLostException(lastError);
    }

    /// <summary>
    /// 取一帧，失败时返回 null。macOS 配套截图连接中断时抛出的 IO 异常视为本次没有帧：
    /// 截图器已丢弃连接，下次截图会重新连接
    /// </summary>
    private static Mat? TryCaptureOnce(IGameCapture? gameCapture, ref Exception? lastError)
    {
        GameCaptureFrame? captureFrame;
        try
        {
            captureFrame = gameCapture?.Capture();
        }
        catch (Exception ex) when (gameCapture is Fischless.GameCapture.MacOS.MacWindowCapture && ex is (IOException or SocketException))
        {
            lastError = ex;
            return null;
        }

        var image = captureFrame?.Frame;
        if (image != null)
        {
            return image;
        }

        captureFrame?.Dispose();
        return null;
    }

    /// <summary>
    /// 从指定截图器取一帧，不重试；失败时返回 null
    /// </summary>
    public static Mat? CaptureGameImageNoRetry(IGameCapture? gameCapture)
    {
        return gameCapture?.Capture()?.Frame;
    }
}
