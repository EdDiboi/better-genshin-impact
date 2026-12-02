using System.IO;
using System.Runtime.InteropServices;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Mask;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.Runtime.Win32;
using BetterGenshinImpact.Service.Interface;
using Fischless.GameCapture.MacOS;
using Microsoft.Extensions.Logging.Abstractions;
using Vanara.PInvoke;

namespace YaaglProbe;

/// <summary>使用与首页相同的 Win32 附着流程，不读取或改写用户已有的设置。</summary>
internal static class RuntimeFixture
{
    /// <summary>确认独立的普通 GUI 程序已在临时测试前缀中显示窗口，防止桌面进入无人使用的空档。</summary>
    public static void WaitForDesktopAnchor()
    {
        HWND window = default;
        bool ready = SpinWait.SpinUntil(() =>
        {
            window = User32.FindWindow("Notepad", null);
            if (window.IsNull || !User32.IsWindowVisible(window)) return false;
            User32.GetWindowThreadProcessId(window, out var pid);
            using var owner = System.Diagnostics.Process.GetProcessById((int)pid);
            return owner.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase);
        }, TimeSpan.FromSeconds(35));
        if (!ready) throw new InvalidOperationException("The independent Wine Notepad window did not appear.");
        Console.WriteLine($"{DateTime.UtcNow:O} QA persistent Notepad HWND 0x{(nint)window:X} is visible.");
    }

    /// <summary>输入失败时记录 Wine 内的窗口和桌面，帮助区分焦点变化与输入桌面不一致。</summary>
    public static void LogInputContext(HWND fixture, string stage = "after exception")
    {
        try
        {
            var foreground = User32.GetForegroundWindow();
            var targetThread = User32.GetWindowThreadProcessId(fixture, out var targetProcess);
            uint senderThread = Kernel32.GetCurrentThreadId();
            var senderDesktop = User32.GetThreadDesktop(senderThread);
            var targetDesktop = User32.GetThreadDesktop(targetThread);
            var station = User32.GetProcessWindowStation();
            const uint readDesktopObjects = 1;
            using var inputDesktop = User32.OpenInputDesktop(0, false, readDesktopObjects);
            int inputError = Marshal.GetLastWin32Error();
            nint active = inputDesktop.DangerousGetHandle();
            var gui = new User32.GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<User32.GUITHREADINFO>() };
            bool hasFocus = User32.GetGUIThreadInfo(targetThread, ref gui);
            Console.Error.WriteLine($"{DateTime.UtcNow:O} QA {stage}, sender TID={senderThread}, active desktop open error={(active == 0 ? inputError : 0)}, " +
                $"target GUI query={hasFocus}, focused HWND=0x{(nint)gui.hwndFocus:X}.");
            Console.Error.WriteLine($"Desktop object identity: sender/target={Same((nint)senderDesktop, (nint)targetDesktop)}, " +
                $"sender/input={Same((nint)senderDesktop, active)}, target/input={Same((nint)targetDesktop, active)}.");
            Console.Error.WriteLine($"Wine input context: fixture 0x{(nint)fixture:X} (PID {targetProcess}, TID {targetThread}), foreground 0x{(nint)foreground:X}.");
            Console.Error.WriteLine($"Window station {Name((nint)station)}, sender desktop {Name((nint)senderDesktop)}, " +
                $"fixture desktop {Name((nint)targetDesktop)}, input desktop {Name(active)}.");
        }
        catch (Exception diagnosticError)
        {
            Console.Error.WriteLine($"Wine input context unavailable: {diagnosticError.Message}");
        }

        static string Same(nint first, nint second)
        {
            if (first == 0 || second == 0) return "unavailable";
            bool same = Kernel32.CompareObjectHandles(first, second);
            int error = Marshal.GetLastWin32Error();
            return same ? "same" : $"false(error={error})";
        }

        static string Name(nint handle) => handle == 0 ? "<unavailable>" :
            User32.GetUserObjectInformation<string>(handle, User32.UserObjectInformationType.UOI_NAME);
    }

    /// <summary>把测试窗口扩到任务引擎所需的最小高度，再绑定实际输入与截图后端。</summary>
    public static GameRuntime Attach(nint window)
    {
        const int requiredHeight = 600;
        if (!User32.GetWindowRect(window, out var outer) || !User32.GetClientRect(window, out var client)
            || !User32.SetWindowPos(window, default, 0, 0, outer.Width, outer.Height + requiredHeight - client.Height,
                User32.SetWindowPosFlags.SWP_NOMOVE | User32.SetWindowPosFlags.SWP_NOZORDER)
            || !SpinWait.SpinUntil(() => User32.GetClientRect(window, out var current)
                && current.Height == requiredHeight, TimeSpan.FromSeconds(5)))
            throw new InvalidDataException("Could not size the runtime fixture to 800x600.");

        var provider = new Win32RuntimeProvider(new FixtureConfig(), NullMaskWindowDrawingBoard.Instance,
            new MaskWindowMapState(), NullLogger<Win32RuntimeProvider>.Instance);
        var runtime = provider.AttachTo(window);
        if (runtime.Capture is MacWindowCapture && runtime.Window.Viewport.Width == 800
            && runtime.Window.Viewport.Height == requiredHeight && runtime.Window.IsForeground)
        {
            Console.WriteLine("PASS production runtime attachment, client viewport and default capture selection.");
            return runtime;
        }
        runtime.Dispose();
        throw new InvalidDataException("The production runtime did not attach to the visible fixture.");
    }

    /// <summary>只提供全新配置，任何尝试保存测试配置的调用都应失败。</summary>
    private sealed class FixtureConfig : IConfigService
    {
        private readonly AllConfig _config = new();
        public AllConfig Get() => _config;
        public AllConfig Read() => _config;
        public void Save() => throw new InvalidOperationException();
        public void Flush() => throw new InvalidOperationException();
        public void Write(AllConfig config) => throw new InvalidOperationException();
    }
}
