using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using Fischless.GameCapture.MacOS;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Keys = System.Windows.Forms.Keys;
using UiMessageBox = Wpf.Ui.Controls.MessageBox;

namespace BetterGenshinImpact.Platform.Wine
{
    /// <summary>
    /// Wine/Linux 兼容性增强插件
    /// 包含：全局环境检测、启动配置、定时轮询工具
    /// </summary>
    public class WinePlatformAddon : IDisposable
    {
        // =============================================================
        //  Part 1: 静态成员 (全局检测、配置、工具方法)
        // =============================================================

        private static bool? _isWineCached;

        /// <summary>
        /// [全局静态] 检查是否运行在 Wine 环境中
        /// </summary>
        public static bool IsRunningOnWine
        {
            get
            {
                _isWineCached ??= CheckIsRunningOnWine();
                return _isWineCached.Value;
            }
        }

        /// <summary>
        /// [全局静态] 应用程序启动初始化配置 (App.xaml.cs 调用)
        /// </summary>
        public static void ApplyApplicationConfig()
        {
            if (IsRunningOnWine)
            {
                if (MacWindowCapture.IsAvailable)
                {
                    ConfigureYaaglOpenCv();
                    // Retina 模式下 Wine 按物理像素工作，放大 BetterGI 的界面
                    MacUiScale.Register();
                    MacGitTimeouts.Apply();
                }

                // Wine 对注入的相对移动套用指针加速，Windows 的原始输入则不会，视角转动会成倍放大
                Fischless.WindowsInput.PointerAccelerationCompensation.Enabled = true;

                // 强制使用软件渲染，解决 WPF 硬件加速在 Wine 下的黑屏/崩溃问题
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                System.Diagnostics.Debug.WriteLine("【兼容层】Wine环境检测：已启用软件渲染模式。");

                // YAAGL 前缀可能没有 Segoe UI；提示控件在独立弹出层中，无法继承主窗体的 MiSans。
                if (MacWindowCapture.IsAvailable && Application.Current is App app)
                {
                    // 点击游戏画面时 macOS 的活动程序与 Wine 的前台窗口保持一致
                    MacOverlayFocus.Register(app);

                    // 显示器配置变化后完整重绘窗口，避免部分区域一直是白色
                    MacDisplayRefresh.Register(app);

                    var font = (FontFamily)app.FindResource("TextThemeFontFamily");
                    app.Resources["ContentControlThemeFontFamily"] = font;

                    // 确认对话框的标题继承窗口字体，保留 WPF-UI 原有的窗口模板。
                    var dialogStyle = new Style(typeof(UiMessageBox), (Style)app.FindResource(typeof(UiMessageBox)));
                    dialogStyle.Setters.Add(new Setter(UiMessageBox.FontFamilyProperty, font));
                    app.Resources[typeof(UiMessageBox)] = dialogStyle;

                    // 导航框架、弹出层与新窗口不继承主窗体字体，未指定字体的内容会落到 Wine 默认的 Tahoma，
                    // 中文显示为方框（Windows 上会回退到微软雅黑）。为这些继承起点补上 MiSans。
                    // 显式指定的等宽字体（Consolas 等）在 Wine 中同样没有中文回退，在其后追加 MiSans。
                    // Loaded 只发给订阅了它的元素，普通 TextBlock 收不到；首次布局的 SizeChanged 则每个元素都会触发。
                    var withChinese = new Dictionary<string, FontFamily>();
                    void UseChineseFallback(object sender)
                    {
                        if (sender is not FrameworkElement element) return;
                        var source = DependencyPropertyHelper.GetValueSource(element, TextElement.FontFamilyProperty).BaseValueSource;
                        if (source == BaseValueSource.Default)
                        {
                            element.SetCurrentValue(TextElement.FontFamilyProperty, font);
                            return;
                        }

                        if (source == BaseValueSource.Inherited
                            || element.GetValue(TextElement.FontFamilyProperty) is not FontFamily family
                            || family.Source.Contains(font.Source, StringComparison.Ordinal))
                            return;

                        if (!withChinese.TryGetValue(family.Source, out var combined))
                        {
                            combined = new FontFamily(font.BaseUri ?? new Uri("pack://application:,,,/"), $"{family.Source}, {font.Source}");
                            withChinese[family.Source] = combined;
                        }

                        element.SetCurrentValue(TextElement.FontFamilyProperty, combined);
                    }

                    EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
                        new RoutedEventHandler((sender, _) => UseChineseFallback(sender)), handledEventsToo: true);
                    EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.SizeChangedEvent,
                        new SizeChangedEventHandler((sender, e) =>
                        {
                            if (e.PreviousSize.IsEmpty || e.PreviousSize is { Width: 0, Height: 0 }) UseChineseFallback(sender);
                        }), handledEventsToo: true);

                    // WPF 自带的列表样式按 Wine 的浅色系统配色绘制选中项，深色界面里选中行变成白底白字。
                    app.Resources[SystemColors.HighlightBrushKey] = new SolidColorBrush(Color.FromArgb(0x55, 0x4C, 0xA0, 0xE0));
                    app.Resources[SystemColors.HighlightTextBrushKey] = Brushes.White;
                    app.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
                    app.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = Brushes.White;
                }
            }
        }

        /// <summary>使用单线程 OpenCV，避免 YAAGL Wine 在并行图像识别期间阻塞。</summary>
        public static void ConfigureYaaglOpenCv() => Cv2.SetNumThreads(1);

        /// <summary>
        /// [全局静态] 检查物理按键状态 (封装 Win32 API)
        /// </summary>
        public static bool IsKeyDown(Keys key)
        {
            // 最高位为 1 表示按下
            return (GetAsyncKeyState((int)key) & 0x8000) != 0;
        }

        /// <summary>
        /// [全局静态] 读取按键的原始异步状态：0x8000 表示正按着，0x0001 表示上次读取以来按过
        /// </summary>
        public static short GetAsyncKeyStateRaw(Keys key) => GetAsyncKeyState((int)key);

        // =============================================================
        //  Part 2: 实例成员 (定时器生命周期管理)
        // =============================================================

        private readonly System.Timers.Timer _pollingTimer;
        private Action? _pollingAction;
        private readonly ILogger? _logger;

        /// <summary>
        /// 构造函数
        /// </summary>
        /// <param name="logger">可选日志记录器</param>
        public WinePlatformAddon(ILogger? logger = null)
        {
            _logger = logger;
            _pollingTimer = new System.Timers.Timer();
            _pollingTimer.Elapsed += OnTimerElapsed;
            // 默认为 AutoReset = true (循环触发)
        }

        /// <summary>
        /// 启动定时任务 (例如：位置同步、按键轮询)
        /// </summary>
        /// <param name="action">每帧执行的回调</param>
        /// <param name="intervalMs">间隔毫秒数</param>
        public void StartPolling(Action action, int intervalMs)
        {
            if (!IsRunningOnWine)
                return; // Windows 环境下直接忽略，不启动定时器

            _pollingAction = action;
            _pollingTimer.Interval = intervalMs;

            if (!_pollingTimer.Enabled)
            {
                _pollingTimer.Start();
                _logger?.LogInformation($"【兼容层】已启动轮询定时器 (Interval: {intervalMs}ms)");
            }
        }

        /// <summary>
        /// 停止定时任务
        /// </summary>
        public void StopPolling()
        {
            if (_pollingTimer.Enabled)
            {
                _pollingTimer.Stop();
            }
        }

        private void OnTimerElapsed(object? sender, System.Timers.ElapsedEventArgs e)
        {
            try
            {
                _pollingAction?.Invoke();
            }
            catch (Exception ex)
            {
                // 避免轮询线程崩溃影响主程序
                _logger?.LogDebug(ex, "WinePlatformAddon Polling Error");
            }
        }

        public void Dispose()
        {
            StopPolling();
            _pollingTimer.Dispose();
        }

        // =============================================================
        //  Part 3: 内部 P/Invoke (对外隐藏)
        // =============================================================

        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport(
            "kernel32.dll",
            CharSet = CharSet.Ansi,
            ExactSpelling = true,
            SetLastError = true
        )]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private static bool CheckIsRunningOnWine()
        {
            try
            {
                IntPtr hModule = GetModuleHandle("ntdll.dll");
                if (hModule == IntPtr.Zero)
                    return false;
                IntPtr fPtr = GetProcAddress(hModule, "wine_get_version");
                return fPtr != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }
    }
}
