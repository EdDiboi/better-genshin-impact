using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using BetterGenshinImpact;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Platform.Wine;
using BetterGenshinImpact.View;
using BetterGenshinImpact.View.Pages;
using BetterGenshinImpact.ViewModel.Pages.View;
using Fischless.GameCapture;
using Wpf.Ui;
using Wpf.Ui.Violeta.Controls;
using UiMessageBox = Wpf.Ui.Controls.MessageBox;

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
        var app = new App();
        app.InitializeComponent();
        WinePlatformAddon.ApplyApplicationConfig();
        if (WinePlatformAddon.IsRunningOnWine && OpenCvSharp.Cv2.GetNumThreads() != 1)
            throw new InvalidDataException("YAAGL startup did not select single-threaded OpenCV.");
        if (app.TryFindResource("TextThemeFontFamily") is not System.Windows.Media.FontFamily font)
            throw new InvalidDataException("App.xaml did not load the packaged font resource.");
        if (WinePlatformAddon.IsRunningOnWine && !Equals(app.FindResource("ContentControlThemeFontFamily"), font))
            throw new InvalidDataException("The toast font does not resolve to the packaged font.");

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
        VerifyNcnnSettings();

        // 使用可见的独立所有者，避免触发主窗体的 LoadedCommand 和后台任务。
        var owner = new Window
        {
            Width = 320, Height = 200, Style = new Style(typeof(Window)), FontFamily = font,
            ShowActivated = false, ShowInTaskbar = false
        };
        owner.Show();
        // Toast 在单独的 HWND 中测量文本，此路径会实际解析随包字体和中文字符。
        var sources = PresentationSource.CurrentSources.OfType<HwndSource>().ToHashSet();
        Toast.Information(owner, "脚本订阅成功");
        if (!PresentationSource.CurrentSources.OfType<HwndSource>().Except(sources).Any(source => source.RootVisual != null))
            throw new InvalidDataException("The subscription toast did not create a popup.");

        // 仅展示并检查真实模板，避免模态消息循环触发应用的托管服务。
        Window dialog = new UiMessageBox { Owner = owner, Title = "脚本订阅", Content = "安装订阅脚本？", PrimaryButtonText = "安装" };
        dialog.Show();
        if (dialog.Template.FindName("Title", dialog) is not System.Windows.Controls.TextBlock title
            || title.Text != dialog.Title || title.ActualWidth <= 0
            || (WinePlatformAddon.IsRunningOnWine && !Equals(title.FontFamily, font)))
            throw new InvalidDataException("The subscription dialog title did not render with the packaged font.");
        dialog.Close();
        owner.Close();
        Console.WriteLine("PASS packaged WPF resources, main HWND, home layout, capture selector, Unicode toast and dialog.");
    }

    /// <summary>验证首次启动、迁移 Windows 配置和恢复默认时均使用 CPU，避免原生 Vulkan 枚举终止 Wine。</summary>
    private static void VerifyNcnnSettings()
    {
        if (new NcnnConfig().ComputeMode != NcnnComputeMode.Cpu)
            throw new InvalidDataException("Fresh YAAGL ncnn settings did not select CPU.");

        var imported = JsonSerializer.Deserialize<NcnnConfig>("""{"ComputeMode":0,"GpuIndex":2}""")!;
        var settings = new NcnnSettingsViewModel(imported);
        try
        {
            if (settings.NcnnComputeModeChoices is not [{ Mode: NcnnComputeMode.Cpu }] || !settings.IsNcnnCpu
                || NcnnBackendSettings.FromConfig(imported).EffectiveGpuIndex != -1)
                throw new InvalidDataException("Imported Vulkan settings did not select the CPU in the UI and model runtime.");

            settings.Activate();
            settings.NcnnComputeMode = NcnnComputeMode.Vulkan;
            settings.ResetToDefault();
            if (!settings.IsNcnnCpu || settings.BuildDraft().EffectiveGpuIndex != -1 || imported.ComputeMode != NcnnComputeMode.Vulkan)
                throw new InvalidDataException("Resetting ncnn settings changed the CPU mode or the imported preference.");
        }
        finally
        {
            settings.Dispose();
        }
        Console.WriteLine("PASS ncnn CPU settings activation, imported Vulkan configuration and reset.");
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
