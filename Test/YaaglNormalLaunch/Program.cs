using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BetterGenshinImpact;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Platform.Wine;
using BetterGenshinImpact.Service.Instance;
using BetterGenshinImpact.Service.Interface;
using Fischless.GameCapture.MacOS;
using OpenCvSharp;
using Vanara.PInvoke;
using Forms = System.Windows.Forms;

namespace YaaglNormalLaunch;

/// <summary>在一次性副本中用同一独立探针代替游戏和配套程序的入口。</summary>
internal static class Program
{
    private const string GameMarker = @"C:\yaagl-normal-launch.game";
    private const string FirstLaunch = "yaagl-normal-launch.first";

    /// <summary>测试游戏由驱动启动，来宾路径只能由未经修改的 Cocoa 宿主启动。</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
            Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
            if (args is ["--game", var title]) return ShowGame(title);
            if (args.Length != 0) throw new InvalidOperationException("The normal launcher supplied unexpected arguments.");
            return CheckLaunch();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    /// <summary>在真实 Wine 桌面上仅创建一个有固定颜色和按键反馈的测试窗体。</summary>
    private static int ShowGame(string title)
    {
        using var game = new Forms.Form
        {
            Text = title, BackColor = Color.Red, ClientSize = new System.Drawing.Size(960, 608),
            StartPosition = Forms.FormStartPosition.Manual, Location = new System.Drawing.Point(20, 40), KeyPreview = true
        };
        game.KeyDown += (_, e) => { if (e.KeyCode == Forms.Keys.F8) game.BackColor = Color.Lime; };
        game.Shown += (_, _) =>
            File.WriteAllText(GameMarker, $"{Process.GetCurrentProcess().ProcessName}|{Environment.ProcessId}");
        using var timer = new Forms.Timer { Interval = 150 };
        timer.Tick += (_, _) => { if (File.Exists("yaagl-normal-launch.stop")) game.Close(); };
        timer.Start();
        Forms.Application.Run(game);
        return 0;
    }

    /// <summary>核对普通启动的可执行文件、工作目录、同一前缀与实际产品配置。</summary>
    private static int CheckLaunch()
    {
        string title = Environment.GetEnvironmentVariable("BETTERGI_MAC_TITLE") ?? "";
        string gameName = title switch { "Genshin Impact" => "GenshinImpact", "原神" => "YuanShen", _ => throw new InvalidDataException("Wrong title.") };
        string game = File.ReadAllText(GameMarker);
        string token = Environment.GetEnvironmentVariable("BETTERGI_MAC_TOKEN") ?? "";
        string port = Environment.GetEnvironmentVariable("BETTERGI_MAC_PORT") ?? "";
        string endpoint = $"{port}|{Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)))}";
        string exe = Environment.ProcessPath ?? "";
        if (!Path.GetFileName(exe).Equals("BetterGI.exe", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetDirectoryName(exe)?.TrimEnd('\\'), Environment.CurrentDirectory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
            || !game.StartsWith(gameName + "|", StringComparison.Ordinal)
            || token.Length != 32 || !ushort.TryParse(port, out ushort p) || p == 0
            || Environment.GetEnvironmentVariable("BETTERGI_MAC_RESTART_CODE") != "75"
            || Environment.GetEnvironmentVariable("WINEESYNC") != "1")
            throw new InvalidDataException($"Unexpected launch: executable={exe}, cwd={Environment.CurrentDirectory}, game={game}, title={title}, esync={Environment.GetEnvironmentVariable("WINEESYNC")}");
        Console.WriteLine($"PASS ordinary launch: {exe}, no arguments, cwd={Environment.CurrentDirectory}, title={title}, game={game}, WINEESYNC=1, restart=75.");
        Console.WriteLine($"Wine prefix reported by guest: {Environment.GetEnvironmentVariable("WINEPREFIX") ?? "(not exported to Win32)"}");
        typeof(InstanceBootstrap).GetMethod("Initialize", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
        using var bootstrap = InstanceBootstrap.Current;
        if (!bootstrap.Context.IsRoot) throw new InvalidDataException("Missing root instance.");
        string configPath = Path.Combine(AppContext.BaseDirectory, "User", "config.json");
        bool first = !File.Exists(FirstLaunch);
        if (File.Exists(configPath) == first) throw new InvalidDataException("Unexpected first-run configuration state.");
        var service = App.GetService<IConfigService>()!;
        var config = service.Get();
        if (config.CaptureMode != "MacWindow") throw new InvalidDataException("Normal-mode config did not select MacWindow.");
        if (first)
        {
            config.NotShowNewVersionNoticeEndVersion = "normal-launch-sentinel";
            File.WriteAllLines(FirstLaunch, [Environment.ProcessId.ToString(), endpoint, game]);
            var wpf = new System.Windows.Application();
            wpf.Dispatcher.BeginInvoke(new Action(() => SystemControl.RestartApplication([], graceful: true)));
            int code = wpf.Run();
            if (code != 75 || Environment.ExitCode != 75 || !File.Exists(configPath)) throw new InvalidDataException("Production restart did not flush first-run config and return 75.");
            Console.WriteLine("PASS first-run config flushed and production WPF graceful restart returned 75.");
            return code;
        }
        var previous = File.ReadAllLines(FirstLaunch);
        if (previous[0] == Environment.ProcessId.ToString() || previous[1] != endpoint || previous[2] != game
            || config.NotShowNewVersionNoticeEndVersion != "normal-launch-sentinel")
            throw new InvalidDataException("Relaunch lost the configuration, game or capture endpoint.");
        Console.WriteLine($"PASS replacement guest PID {Environment.ProcessId} (previous {previous[0]}) retained the same endpoint, game process and config.");
        WinePlatformAddon.ConfigureYaaglOpenCv();
        var provider = App.GetService<Win32RuntimeProvider>()!;
        using var runtime = provider.AcquireAsync(default).GetAwaiter().GetResult() ?? throw new InvalidOperationException("Game acquisition failed.");
        var window = (Win32GameWindow)runtime.Window;
        var hwnd = User32.FindWindow(null, title);
        User32.GetWindowThreadProcessId(hwnd, out var pid);
        if (!window.IsAlive || !window.IsForeground || window.ProcessName != gameName || game != $"{gameName}|{pid}"
            || (nint)hwnd != SystemControl.FindGenshinImpactHandle() || runtime.Capture is not MacWindowCapture)
            throw new InvalidOperationException("Acquisition targeted an unexpected game or capture mode.");
        void ReadColor(Color color)
        {
            for (int i = 0; i < 70; i++)
            {
                using var frame = runtime.Capture.Capture();
                if (frame != null && frame.Frame.Width == 960 && frame.Frame.Height == 608)
                {
                    var pixel = frame.Frame.At<Vec3b>(128, 192);
                    if (Math.Abs(pixel[0] - color.B) < 16 && Math.Abs(pixel[1] - color.G) < 16 && Math.Abs(pixel[2] - color.R) < 16) return;
                }
                Thread.Sleep(100);
            }
            throw new InvalidDataException($"Expected {color.Name} pixels from the selected game.");
        }
        ReadColor(Color.Red);
        if ((nint)User32.GetForegroundWindow() != (nint)hwnd) throw new InvalidOperationException("Fixture lost foreground focus.");
        runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_F8);
        ReadColor(Color.Lime);
        Console.WriteLine($"PASS production AcquireAsync selected {gameName} ({title}) PID {pid}, captured red, delivered F8 to the fixture and captured green.");
        using var wrong = new Forms.Form { Text = "Unrelated title" };
        using var rejected = new MacWindowCapture();
        try
        {
            rejected.Start(wrong.Handle);
            throw new InvalidDataException("A different Win32 title was accepted.");
        }
        catch (InvalidOperationException e) when (e.Message.Contains("does not match")) { }
        try
        {
            Environment.SetEnvironmentVariable("BETTERGI_MAC_TOKEN", Guid.NewGuid().ToString("N"));
            rejected.Start((nint)hwnd);
            throw new InvalidDataException("An unrelated capture token was accepted.");
        }
        catch (IOException e) when (e.Message.Contains("rejected this connection")) { }
        finally { Environment.SetEnvironmentVariable("BETTERGI_MAC_TOKEN", token); }
        Console.WriteLine("PASS client rejected a mismatched HWND title and host rejected an unrelated capture token.");
        return 0;
    }
}
