using System.IO;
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
