using System.ComponentModel;
using System.Runtime.InteropServices;
using Vanara.PInvoke;

namespace Fischless.WindowsInput;

internal class WindowsInputMessageDispatcher : IInputMessageDispatcher
{
    public void DispatchInput(User32.INPUT[] inputs)
    {
        if (inputs == null)
        {
            throw new ArgumentNullException(nameof(inputs));
        }

        if (inputs.Length == 0)
        {
            throw new ArgumentException("The input array was empty", nameof(inputs));
        }

        uint requested = (uint)inputs.Length;
        uint accepted = User32.SendInput(requested, inputs, Marshal.SizeOf<User32.INPUT>());
        if (accepted != requested)
        {
            // 先保留本次 SendInput 的错误码。部分输入可能已送达，不能重发整批事件。
            int error = Marshal.GetLastWin32Error();
            string hint = Environment.GetEnvironmentVariable("BETTERGI_MAC_TOKEN") is { Length: 32 }
                ? "请确认 BetterGI 和游戏通过同一个 YAAGL 实例启动，且游戏窗口位于前台。"
                : "请检查程序与游戏的权限级别，以及安全软件是否拦截了输入。";
            throw new Win32Exception(error, $"SendInput accepted {accepted}/{requested} events (Win32 error {error}). {hint}");
        }
    }
}
