using System;
using System.Diagnostics;
using System.IO;
using Fischless.GameCapture.MacOS;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// 在 macOS 上把游戏所在的本机进程切到前台。
/// macOS 14 起后台进程无法抢占前台，Wine 的 SetForegroundWindow 只能改变 Win32 焦点，随后又被当前活动的本机程序改回。
/// 通过系统事件（System Events）切换前台进程后，Wine 会同步 Win32 焦点。
/// </summary>
internal static class MacAppActivation
{
    /// <summary>
    /// 按 Windows 命令行（$1 为完整路径，$2 为不含扩展名的程序名）找到游戏的本机进程号，存入 pid；找不到时以 3 退出。
    /// </summary>
    internal const string FindGamePidScript = """
        exec </dev/null >/dev/null 2>&1
        pid=$(ps -axww -o pid=,args= | BGI_EXE="$1" BGI_NAME="$2" awk '
          BEGIN { exe = ENVIRON["BGI_EXE"]; name = "\\" ENVIRON["BGI_NAME"] ".exe" }
          { line = $0; sub(/^ *[0-9]+ /, "", line) }
          index(line, exe) == 1 { print $1; found = 1; exit }
          fallback == "" && index(line, name) && line !~ /^[Cc]:\\[Ww]indows\\/ { fallback = $1 }
          END { if (!found && fallback != "") print fallback }')
        [ -n "$pid" ] || exit 3

        """;

    /// <summary>按 Windows 命令行找到游戏的本机进程号，再请求系统事件将其置于前台。</summary>
    private const string Script = FindGamePidScript + """
        exec /usr/bin/osascript -e 'on run argv' \
          -e 'tell application "System Events" to set frontmost of (first process whose unix id is ((item 1 of argv) as integer)) to true' \
          -e 'end run' "$pid"
        """;

    /// <summary>最近一次请求的时间，避免焦点恢复循环频繁启动进程。</summary>
    private static long _lastRequest;

    /// <summary>
    /// 以 /bin/sh 执行脚本：$1、$2 为指定进程的完整路径和程序名，供 <see cref="FindGamePidScript"/> 使用，其后为附加参数。
    /// Wine 直接执行本机程序：不会返回 Win32 进程句柄，也不传递 Windows 环境变量，参数需通过命令行传入。
    /// </summary>
    internal static bool StartShell(string script, uint processId, params string[] extraArgs)
    {
        if (processId == 0 || processId == Environment.ProcessId)
        {
            return false;
        }

        using var process = Process.GetProcessById((int)processId);
        string exe;
        try
        {
            exe = process.MainModule?.FileName ?? string.Empty;
        }
        catch (Exception)
        {
            exe = string.Empty;
        }

        var startInfo = new ProcessStartInfo("/bin/sh") { UseShellExecute = false };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add("sh");
        startInfo.ArgumentList.Add(exe);
        startInfo.ArgumentList.Add(string.IsNullOrEmpty(exe) ? process.ProcessName : Path.GetFileNameWithoutExtension(exe));
        foreach (var arg in extraArgs)
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process.Start(startInfo)?.Dispose();
        return true;
    }

    /// <summary>请求 macOS 激活拥有指定窗口的进程；非 YAAGL 配套环境下不执行任何操作。</summary>
    /// <returns>是否已发出激活请求</returns>
    public static bool RequestActivation(nint hWnd)
    {
        if (!MacWindowCapture.IsAvailable || hWnd == 0)
        {
            return false;
        }

        var now = Environment.TickCount64;
        if (now - _lastRequest < 250)
        {
            return false;
        }

        _lastRequest = now;
        try
        {
            User32.GetWindowThreadProcessId(hWnd, out var processId);
            if (processId == 0 || processId == Environment.ProcessId)
            {
                return false;
            }

            return StartShell(Script, processId);
        }
        catch (Exception e)
        {
            Debug.WriteLine($"macOS 前台切换失败：{e.Message}");
            return false;
        }
    }
}
