using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using BetterGenshinImpact;
using BetterGenshinImpact.Platform.Wine;
using BetterGenshinImpact.View;
using BetterGenshinImpact.View.Pages;
using Fischless.GameCapture;
using Wpf.Ui;

namespace YaaglProbe;

/// <summary>独立检查主窗体和首页的 XAML、依赖注入和布局，不启动应用的托管服务。</summary>
internal static class LayoutFixture
{
    /// <summary>用全新配置在测试进程内创建实际窗口句柄、导航控件和首页。</summary>
    public static void Verify()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "User", "config.json")))
            throw new InvalidOperationException("Run --layout in a fresh disposable copy of the package.");

        Environment.SetEnvironmentVariable("BETTERGI_MAC_TOKEN", Guid.NewGuid().ToString("N"));
        // App.xaml 内的相对 pack URI 按入口程序集查找资源。
        Assembly.SetEntryAssembly(typeof(App).Assembly);
        WinePlatformAddon.ApplyApplicationConfig();
        var app = new App();
        app.InitializeComponent();
        if (app.TryFindResource("TextThemeFontFamily") is not System.Windows.Media.FontFamily)
            throw new InvalidDataException("App.xaml did not load the packaged font resource.");

        if (App.GetService<INavigationWindow>() is not MainWindow window
            || window.DataContext != window.ViewModel || window.Content is not FrameworkElement content
            || new WindowInteropHelper(window).EnsureHandle() == IntPtr.Zero)
            throw new InvalidDataException("The main navigation window did not initialize.");
        CheckLayout(content, 1280, 720);

        var page = App.GetService<HomePage>();
        if (page == null || page.DataContext != page.ViewModel || !page.ViewModel.HasMacCapture
            || !page.ViewModel.ModeNames.Any(item => item.EnumName == nameof(CaptureModes.MacWindow)))
            throw new InvalidDataException("The home page did not expose the macOS capture backend.");
        CheckLayout(page, 1024, 640);
        Console.WriteLine("PASS packaged WPF resources, main HWND, dependency injection, home layout and capture selector.");
    }

    /// <summary>执行 WPF 测量、排列和模板实例化并确认视觉树已创建。</summary>
    private static void CheckLayout(FrameworkElement element, int width, int height)
    {
        element.Measure(new System.Windows.Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        if (element.ActualWidth <= 0 || element.ActualHeight <= 0 || VisualTreeHelper.GetChildrenCount(element) == 0)
            throw new InvalidDataException($"Empty WPF layout for {element.GetType().Name}.");
    }
}
