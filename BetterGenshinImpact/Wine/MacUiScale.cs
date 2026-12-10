using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using Fischless.GameCapture.MacOS;
using Microsoft.Win32;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// YAAGL 开启 Retina 模式后，Wine 使用屏幕的物理像素，但仍按 96 DPI 报告显示缩放，BetterGI 的界面会缩小一半。
/// 游戏需要物理像素才能在 1920×1080 下保持与 Windows 相近的窗口大小，因此只放大 BetterGI 自己的界面：
/// 窗口、对话框与弹出菜单按显示器的 backing scale 缩放，与游戏画面逐像素对齐的遮罩窗口保持原样。
/// </summary>
internal static class MacUiScale
{
    /// <summary>需要与游戏像素对齐或固定尺寸的窗口，不做缩放。</summary>
    private static readonly string[] ExcludedWindows = ["MaskWindow", "HtmlMaskWindow", "CloudWebHostWindow"];

    private static readonly ConditionalWeakTable<FrameworkElement, object> Scaled = new();

    /// <summary>界面缩放倍数；非 YAAGL 配套环境或未开启 Retina 模式时为 1。</summary>
    public static double Factor { get; } = ComputeFactor();

    /// <summary>主实例启动时调用：为之后创建的窗口与弹出层注册缩放。</summary>
    public static void Register()
    {
        if (Factor <= 1) return;
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnElementLoaded), handledEventsToo: true);
    }

    private static double ComputeFactor()
    {
        if (!MacWindowCapture.IsAvailable) return 1;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Wine\Mac Driver");
            if (!string.Equals(key?.GetValue("RetinaMode") as string, "y", StringComparison.OrdinalIgnoreCase)) return 1;
        }
        catch (Exception)
        {
            return 1;
        }

        return double.TryParse(Environment.GetEnvironmentVariable("BETTERGI_MAC_BACKING_SCALE"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var scale) && scale is > 1 and <= 4 ? scale : 1;
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        switch (sender)
        {
            case Window window:
                ScaleWindow(window);
                break;
            // 弹出菜单、下拉框与提示位于独立的 PopupRoot，不继承窗口的 LayoutTransform
            case FrameworkElement element when VisualTreeHelper.GetParent(element)?.GetType().Name == "PopupRoot":
                if (Scaled.TryAdd(element, Factor))
                    element.LayoutTransform = Combine(element.LayoutTransform);
                break;
        }
    }

    private static void ScaleWindow(Window window)
    {
        if (Array.IndexOf(ExcludedWindows, window.GetType().Name) >= 0) return;
        if (VisualTreeHelper.GetChildrenCount(window) == 0 || VisualTreeHelper.GetChild(window, 0) is not FrameworkElement content) return;
        if (!Scaled.TryAdd(window, Factor)) return;

        var oldWidth = window.ActualWidth;
        var oldHeight = window.ActualHeight;
        content.LayoutTransform = Combine(content.LayoutTransform);

        if (window.SizeToContent != SizeToContent.WidthAndHeight && window.WindowState == WindowState.Normal)
        {
            window.MinWidth *= Factor;
            window.MinHeight *= Factor;
            if (!double.IsInfinity(window.MaxWidth)) window.MaxWidth *= Factor;
            if (!double.IsInfinity(window.MaxHeight)) window.MaxHeight *= Factor;
            if (window.SizeToContent is not SizeToContent.Width) window.Width = oldWidth * Factor;
            if (window.SizeToContent is not SizeToContent.Height) window.Height = oldHeight * Factor;
        }

        // 保持窗口中心不变，并留在主显示器的工作区内
        window.UpdateLayout();
        var area = SystemParameters.WorkArea;
        var left = window.Left - (window.ActualWidth - oldWidth) / 2;
        var top = window.Top - (window.ActualHeight - oldHeight) / 2;
        window.Left = Math.Max(area.Left, Math.Min(left, area.Right - window.ActualWidth));
        window.Top = Math.Max(area.Top, Math.Min(top, area.Bottom - window.ActualHeight));
    }

    private static Transform Combine(Transform? existing)
    {
        var scale = new ScaleTransform(Factor, Factor);
        if (existing == null || existing.Value.IsIdentity) return scale;
        return new TransformGroup { Children = { existing, scale } };
    }
}
