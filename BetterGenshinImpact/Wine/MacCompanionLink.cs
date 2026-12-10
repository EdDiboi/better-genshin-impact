using System;
using System.Buffers.Binary;
using System.Threading;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.ViewModel.Pages;
using Fischless.GameCapture.MacOS;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// 与 macOS 配套程序保持一条控制连接。
/// YAAGL 启动或退出游戏前会等待前缀内所有 Wine 进程结束，配套程序据此请求 BetterGI 暂时退出，游戏窗口出现后再重新打开。
/// </summary>
internal static class MacCompanionLink
{
    /// <summary>配套程序请求暂时退出的指令。</summary>
    private const byte StepAsideCommand = (byte)'Q';

    /// <summary>游戏窗口出现后，配套程序请求启动截图器的指令。</summary>
    private const byte StartCaptureCommand = (byte)'S';

    /// <summary>是否已启动监听线程。</summary>
    private static int _started;

    /// <summary>主实例启动后调用；非配套环境下不执行任何操作。</summary>
    public static void Start()
    {
        if (!MacWindowCapture.IsAvailable
            || !int.TryParse(Environment.GetEnvironmentVariable("BETTERGI_MAC_PAUSE_CODE"), out var exitCode)
            || exitCode is <= 0 or >= 126
            || Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        new Thread(() => Listen(exitCode)) { IsBackground = true, Name = "YAAGL companion link" }.Start();
    }

    /// <summary>声明控制连接，然后等待配套程序的指令。</summary>
    private static void Listen(int exitCode)
    {
        try
        {
            using var client = MacWindowCapture.Connect();
            client.ReceiveTimeout = 0;
            var stream = client.GetStream();
            Span<byte> hello = stackalloc byte[40];
            hello.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(hello, MacWindowCapture.ControlMagic);
            stream.Write(hello);

            int command;
            while ((command = stream.ReadByte()) >= 0)
            {
                if (command == StepAsideCommand)
                {
                    StepAside(exitCode);
                    return;
                }

                if (command == StartCaptureCommand)
                {
                    StartCapture();
                }
            }
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"YAAGL 配套程序控制连接已断开：{e.Message}");
        }
    }

    /// <summary>与命令行参数 start 相同：截图器未启动时启动它。</summary>
    private static void StartCapture()
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var home = App.GetService<HomePageViewModel>();
            if (home is { IsTriggerButtonChecked: false })
            {
                _ = home.OnStartTriggerAsync();
            }
        });
    }

    /// <summary>保存配置后以约定的退出码关闭，配套程序会在 YAAGL 完成操作后重新打开 BetterGI。</summary>
    private static void StepAside(int exitCode)
    {
        var app = System.Windows.Application.Current;
        if (app == null)
        {
            Environment.Exit(exitCode);
            return;
        }

        app.Dispatcher.BeginInvoke(() =>
        {
            App.GetService<IConfigService>()?.Flush();
            Environment.ExitCode = exitCode;
            app.Shutdown(exitCode);
        });
    }
}
