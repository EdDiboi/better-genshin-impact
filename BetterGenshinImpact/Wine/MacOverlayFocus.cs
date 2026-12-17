using System;
using System.ComponentModel;
using System.Text;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service.Interface;
using System.Windows;
using System.Windows.Interop;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// 让 macOS 的活动程序跟随 Wine 的前台窗口。
/// 遮罩等点击穿透窗口在 macOS 上仍是真实窗口：点击游戏画面时先落在遮罩上，系统会激活 BetterGI，
/// 而 Wine 把点击转给游戏，游戏随即成为 Win32 前台。键盘（包括 Esc）此时发给 BetterGI，
/// 游戏也无法锁定、隐藏鼠标，每次把指针移回中心都被当作新的移动，视角会持续高速旋转。
/// </summary>
internal static class MacOverlayFocus
{
    /// <summary>原神窗口的类名。</summary>
    private const string GameWindowClass = "UnityWndClass";

    /// <summary>
    /// 遮罩上 Wine 兼容背景的替代色。macOS 只把完全透明的像素交给下层窗口，
    /// 默认的半透明黑色会让整块遮罩接收鼠标：游戏无法隐藏、锁定指针，视角持续高速旋转。
    /// </summary>
    private const string TransparentOverlayBackground = "#00000000";

    public static void Register(Application app)
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnWindowLoaded), handledEventsToo: true);
        app.Deactivated += OnDeactivated;
    }

    /// <summary>默认的 Wine 兼容背景改为完全透明；用户自定义的颜色保持不变。</summary>
    private static void UseTransparentOverlayBackground()
    {
        if (App.GetService<IConfigService>()?.Get().MaskWindowConfig is not { } config) return;
        Apply();
        PropertyChangedEventManager.AddHandler(config, (_, _) => Apply(), nameof(MaskWindowConfig.WineOverlayBackgroundColor));

        void Apply()
        {
            if (config.WineOverlayBackgroundColor == MaskWindowConfig.DefaultWineOverlayBackgroundColor)
            {
                config.WineOverlayBackgroundColor = TransparentOverlayBackground;
            }
        }
    }

    /// <summary>点击穿透窗口不再在被点击时激活 BetterGI。</summary>
    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Window window) return;
        if (window is BetterGenshinImpact.View.MaskWindow)
        {
            UseTransparentOverlayBackground();
            // 遮罩窗口本身的背景（默认 #01000000）在 macOS 上同样会接住鼠标：点进游戏时点击落在遮罩上，
            // 游戏收不到这次点击，无法隐藏和锁定指针。没有内容的区域改为完全透明，让点击直接落到游戏窗口
            window.Background = System.Windows.Media.Brushes.Transparent;
        }
        var hWnd = new WindowInteropHelper(window).Handle;
        if (hWnd == 0) return;

        var style = User32.GetWindowLong(hWnd, User32.WindowLongFlags.GWL_EXSTYLE);
        const int clickThrough = (int)(User32.WindowStylesEx.WS_EX_TRANSPARENT | User32.WindowStylesEx.WS_EX_LAYERED);
        const int noActivate = (int)User32.WindowStylesEx.WS_EX_NOACTIVATE;
        if ((style & clickThrough) == clickThrough && (style & noActivate) == 0)
        {
            _ = User32.SetWindowLong(hWnd, User32.WindowLongFlags.GWL_EXSTYLE, style | noActivate);
        }
    }

    /// <summary>游戏成为 Win32 前台时，同时把游戏切换为 macOS 的活动程序。</summary>
    private static void OnDeactivated(object? sender, EventArgs e)
    {
        var foreground = (nint)User32.GetForegroundWindow();
        if (foreground == 0) return;

        var className = new StringBuilder(64);
        if (User32.GetClassName(foreground, className, className.Capacity) > 0
            && className.ToString() == GameWindowClass)
        {
            MacAppActivation.RequestActivation(foreground);
        }
    }
}
