using System.Diagnostics;
using System.Drawing;
using System.IO;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.OCR.Paddle;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask;
using Fischless.GameCapture;
using BetterGenshinImpact.Core.Input.Backends.Win32;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Platform.Wine;
using Microsoft.ClearScript.V8;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;
using SixLabors.ImageSharp.PixelFormats;
using Vanara.PInvoke;
using Image = SixLabors.ImageSharp.Image;
using Size = System.Drawing.Size;

namespace YaaglProbe;

/// <summary>在 Wine 游戏前缀内验证窗口绑定、截图、输入和本地推理。</summary>
internal static class Program
{
    private const string Title = "BetterGI YAAGL test window";

    /// <summary>命令行启动测试窗口或验证进程，失败时返回非零退出码。</summary>
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            if (args is ["--verify"] or ["--models"]) WinePlatformAddon.ConfigureYaaglOpenCv();
            switch (args.SingleOrDefault())
            {
                case "--wait-anchor": RuntimeFixture.WaitForDesktopAnchor(); break;
                case "--window": RunWindow(false); break;
                case "--window-d3d": RunWindow(true); break;
                case "--d3d": D3dFixture.VerifyPresentation(); break;
                case "--restart-probe":
                    if (!int.TryParse(Environment.GetEnvironmentVariable("BETTERGI_MAC_RESTART_CODE"), out var code)
                        || code is <= 0 or >= 126) throw new InvalidOperationException("Missing launcher restart status.");
                    return code;
                case "--verify":
                    VerifyWindow(CaptureModes.MacWindow);
                    VerifyPreview(CaptureModes.MacWindow);
                    VerifyModels();
                    break;
                case "--wpf": VerifyPreview(CaptureModes.BitBlt); break;
                case "--gdi": VerifyWindow(CaptureModes.BitBlt); break;
                case "--transport": FixtureTransport.Verify(Title, () => VerifyWindow(CaptureModes.MacWindow)); break;
                case "--models": VerifyModels(); break;
                case "--layout": LayoutFixture.Verify(); break;
                default: return 2;
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            if (error is System.ComponentModel.Win32Exception && args is ["--verify"] or ["--gdi"] or ["--transport"])
                RuntimeFixture.LogInputContext(User32.FindWindow(null, Title));
            return 1;
        }
    }

    /// <summary>测试通过实际输入事件改变像素，并在鼠标命中后移动和调整窗口大小。</summary>
    private static void RunWindow(bool useD3d)
    {
        using var form = new Form { Text = Title, StartPosition = FormStartPosition.Manual,
            Location = new System.Drawing.Point(60, 50), ClientSize = new Size(800, 450), KeyPreview = true };
        Color state = Color.Red;
        using var graphics = useD3d ? new D3dFixture(form) : null;
        using var refresh = new System.Windows.Forms.Timer { Interval = 33 };
        if (graphics != null)
        {
            refresh.Tick += (_, _) => graphics.Draw(form.ClientSize, state);
            refresh.Start();
        }
        else
        {
            // 缩小时系统可保留旧客户区的像素，需要重画位于新右下角的标记。
            form.ClientSizeChanged += (_, _) => form.Invalidate();
            form.Paint += (_, e) =>
            {
                e.Graphics.Clear(state);
                e.Graphics.FillRectangle(Brushes.Blue, 0, 0, 40, 24);
                e.Graphics.FillRectangle(Brushes.Lime, form.ClientSize.Width - 16, form.ClientSize.Height - 16, 16, 16);
            };
        }
        form.Shown += (_, _) => LogPointer("receiver-shown", form.Handle);
        form.MouseMove += (_, e) => Console.WriteLine($"QA receiver move {e.X},{e.Y}.");
        form.MouseDown += (_, e) => { Console.WriteLine($"QA receiver down {e.X},{e.Y}."); LogPointer("receiver-down", form.Handle); };
        form.MouseUp += (_, e) => Console.WriteLine($"QA receiver up {e.X},{e.Y}.");
        form.KeyDown += (_, e) => { if (e.KeyCode == Keys.F8) { state = Color.Lime; form.Invalidate(); } };
        form.MouseClick += (_, e) =>
        {
            Console.WriteLine($"QA receiver click {e.X},{e.Y}.");
            if (state != Color.Lime || Math.Abs(e.X - 230) > 3 || Math.Abs(e.Y - 160) > 3) return;
            form.Location = new System.Drawing.Point(140, 100);
            form.ClientSize = new Size(960, 540);
            state = Color.Red;
            form.Invalidate();
        };
        using var timer = new System.Windows.Forms.Timer { Interval = 180000 };
        timer.Tick += (_, _) => form.Close();
        timer.Start();
        Application.Run(form);
    }

    /// <summary>同一前缀内按进程发现测试窗口，仅在该窗口处于前台时发送测试输入。</summary>
    private static void VerifyWindow(CaptureModes mode)
    {
        if (mode == CaptureModes.MacWindow && (nameof(CaptureModes.WindowsGraphicsCapture).ToCaptureMode() != mode
            || nameof(CaptureModes.BitBlt).ToCaptureMode() != CaptureModes.BitBlt
            || "0".ToCaptureMode() != CaptureModes.BitBlt))
            throw new InvalidOperationException("Unexpected capture mode when opening an existing configuration.");
        nint hwnd = SystemControl.FindHandleByProcessName("YaaglProbe");
        if (hwnd == 0 || hwnd != (nint)User32.FindWindow(null, Title))
            throw new InvalidOperationException("Cannot resolve the fixture by process and window title.");
        SystemControl.ActivateWindow(hwnd);
        using var runtime = mode == CaptureModes.MacWindow ? RuntimeFixture.Attach(hwnd) : null;
        using var gdiCapture = runtime == null ? GameCaptureFactory.Create(mode) : null;
        gdiCapture?.Start(hwnd, new() { ["autoFixWin11BitBlt"] = false });
        var capture = runtime?.Capture ?? gdiCapture!;
        using var inputBackend = runtime?.Input ?? new Win32InputBackend(hwnd);
        var input = inputBackend.Foreground;
        int initialHeight = runtime == null ? 450 : 600;
        WaitForColor(2, 800, initialHeight);
        EnsureForeground();
        input.Keyboard.KeyPress(User32.VK.VK_F8);
        WaitForColor(1, 800, initialHeight);
        EnsureForeground();
        POINT origin = default;
        if (!User32.ClientToScreen(hwnd, ref origin)) throw new InvalidOperationException("ClientToScreen failed.");
        var screen = PrimaryScreen.WorkingArea;
        var metrics = new Size(User32.GetSystemMetrics(User32.SystemMetric.SM_CXSCREEN), User32.GetSystemMetrics(User32.SystemMetric.SM_CYSCREEN));
        LogPointer("sender-before", hwnd);
        void TryMove(string label, Size extent)
        {
            double x = (origin.X + 230.5) * 65535 / extent.Width, y = (origin.Y + 160.5) * 65535 / extent.Height;
            Console.WriteLine($"QA sender {label}: screen target {origin.X+230},{origin.Y+160}; normalize by {extent.Width}x{extent.Height}, request {x:F2},{y:F2}.");
            EnsureForeground();
            input.Mouse.MoveMouseTo(x, y);
            LogPointer(label + "-immediate", hwnd);
            Thread.Sleep(180);
            LogPointer(label + "-settled", hwnd);
        }
        TryMove("system-metrics", metrics);
        TryMove("production", screen);
        EnsureForeground();
        input.Mouse.LeftButtonClick();
        Thread.Sleep(350);
        User32.GetClientRect(hwnd, out var afterClick);
        if (afterClick.Width == 800 && screen != metrics)
        {
            TryMove("system-metrics-retry", metrics);
            EnsureForeground();
            input.Mouse.LeftButtonClick();
            Thread.Sleep(350);
        }
        User32.GetClientRect(hwnd, out afterClick);
        if (afterClick.Width == 800)
        {
            EnsureForeground();
            Console.WriteLine("QA diagnostic comparing Win32 SetCursorPos at the requested screen position.");
            User32.SetCursorPos(origin.X + 230, origin.Y + 160);
            LogPointer("set-pos-immediate", hwnd);
            Thread.Sleep(180);
            LogPointer("set-pos-settled", hwnd);
            EnsureForeground();
            input.Mouse.LeftButtonClick();
            Thread.Sleep(350);
        }
        WaitForColor(2, 960, 540);
        // 保持客户区原点，缩小后再还原，让四角校验能发现宿主仍在使用旧的原生窗口大小。
        ResizeAtSameOrigin(800, 450);
        ResizeAtSameOrigin(960, 540);
        Console.WriteLine($"PASS {mode}: process discovery, BGR, client bounds, key, click, move, grow and same-origin shrink.");
        // 只测量读取一张已提交帧的开销；游戏渲染、输入响应和识别耗时另计。
        if (mode == CaptureModes.MacWindow)
        {
            var timings = new double[40];
            for (int i = 0; i < timings.Length; i++)
            {
                long start = Stopwatch.GetTimestamp();
                using var sample = capture.Capture();
                if (sample?.Frame.Width != 960 || sample.Frame.Height != 540)
                    throw new InvalidDataException("Lost the resized client during repeated capture.");
                timings[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Array.Sort(timings);
            double median = (timings[19] + timings[20]) / 2;
            Console.WriteLine($"960x540 capture and BGRA-to-BGR conversion, 40 reads of the current frame: median {median:F1} ms, p95 {timings[37]:F1} ms.");
        }

        void EnsureForeground()
        {
            if ((nint)User32.GetForegroundWindow() != hwnd) throw new InvalidOperationException("Fixture lost focus.");
        }

        void ResizeAtSameOrigin(int width, int height)
        {
            POINT before = default, after = default;
            if (!User32.ClientToScreen(hwnd, ref before) || !User32.GetWindowRect(hwnd, out var outer)
                || !User32.GetClientRect(hwnd, out var client)
                || !User32.SetWindowPos(hwnd, default, 0, 0, outer.Width + width - client.Width,
                    outer.Height + height - client.Height, User32.SetWindowPosFlags.SWP_NOMOVE | User32.SetWindowPosFlags.SWP_NOZORDER))
                throw new InvalidOperationException("Could not resize the fixture in place.");
            WaitForColor(2, width, height);
            if (!User32.ClientToScreen(hwnd, ref after) || after.X != before.X || after.Y != before.Y)
                throw new InvalidDataException("The fixture moved during the in-place resize.");
        }

        void WaitForColor(int channel, int width, int height)
        {
            bool Matches(Vec3b pixel, int dominant) => pixel[dominant] > 235 &&
                pixel[(dominant + 1) % 3] < 20 && pixel[(dominant + 2) % 3] < 20;
            var watch = Stopwatch.StartNew();
            string observed = "no nonempty frame";
            while (watch.Elapsed < TimeSpan.FromSeconds(10))
            {
                using var frame = capture.Capture();
                if (frame != null && !frame.Frame.Empty())
                {
                    var mat = frame.Frame;
                    if (mat.Type() == MatType.CV_8UC3 && mat.Width > 100 && mat.Height > 100)
                        observed = $"{mat.Width}x{mat.Height}, BGR center={mat.At<Vec3b>(100,100)}, top marker={mat.At<Vec3b>(10,8)}, bottom marker={mat.At<Vec3b>(mat.Height-9,mat.Width-9)}";
                    else observed = $"{mat.Width}x{mat.Height} {mat.Type()}";
                }
                if (frame != null && frame.Frame.Width == width && frame.Frame.Height == height &&
                    frame.Frame.Type() == MatType.CV_8UC3 && Matches(frame.Frame.At<Vec3b>(100, 100), channel) &&
                    Matches(frame.Frame.At<Vec3b>(10, 8), 0) && Matches(frame.Frame.At<Vec3b>(10, 37), 0) &&
                    Matches(frame.Frame.At<Vec3b>(10, 44), channel) &&
                    Matches(frame.Frame.At<Vec3b>(10, width - 9), channel) &&
                    Matches(frame.Frame.At<Vec3b>(height - 9, 8), channel) &&
                    Matches(frame.Frame.At<Vec3b>(frame.Frame.Height - 14, width - 14), 1))
                {
                    POINT at = default;
                    if (!User32.ClientToScreen(hwnd, ref at)) throw new InvalidOperationException("Fixture disappeared.");
                    if (mode == CaptureModes.MacWindow && (frame.CaptureRect?.Left != at.X || frame.CaptureRect?.Top != at.Y))
                        throw new InvalidDataException("Incorrect frame origin.");
                    Console.WriteLine($"PASS {mode} color channel {channel}, client {width}x{frame.Frame.Height} at {at.X},{at.Y}.");
                    return;
                }
                Thread.Sleep(35);
            }
            User32.GetWindowRect(hwnd, out var outer);
            User32.GetClientRect(hwnd, out var client);
            POINT origin = default;
            User32.ClientToScreen(hwnd, ref origin);
            using var diagnostic = capture.Capture();
            if (diagnostic != null && !diagnostic.Frame.Empty())
            {
                var path = Path.Combine(Path.GetTempPath(), "BetterGI-synthetic-fixture.png");
                diagnostic.Frame.SaveImage(path);
                Console.Error.WriteLine($"Saved synthetic fixture frame to {path}");
            }
            throw new InvalidDataException($"Expected channel {channel} at width {width}, observed {observed}. " +
                $"Win32 outer {outer.Left},{outer.Top} {outer.Width}x{outer.Height}, client {origin.X},{origin.Y} {client.Width}x{client.Height}.");
        }
    }

    private static void LogPointer(string label, nint hwnd)
    {
        User32.GetCursorPos(out var cursor);
        var client = cursor;
        User32.ScreenToClient(hwnd, ref client);
        var metrics = new Size(User32.GetSystemMetrics(User32.SystemMetric.SM_CXSCREEN), User32.GetSystemMetrics(User32.SystemMetric.SM_CYSCREEN));
        var gdi = PrimaryScreen.WorkingArea;
        Console.WriteLine($"QA {label}: cursor screen {cursor.X},{cursor.Y}; client {client.X},{client.Y}; metrics {metrics.Width}x{metrics.Height}, GDI {gdi.Width}x{gdi.Height}, Forms primary {Screen.PrimaryScreen?.Bounds}, Forms work {Screen.PrimaryScreen?.WorkingArea}.");
    }

    /// <summary>通过 WPF 实际渲染循环检查产品的截图测试窗口已展示客户区图像。</summary>
    private static void VerifyPreview(CaptureModes mode)
    {
        var hwnd = User32.FindWindow(null, Title);
        if (hwnd.IsNull) throw new InvalidOperationException("Missing preview fixture.");
        BetterGenshinImpact.Platform.Wine.WinePlatformAddon.ApplyApplicationConfig();
        var app = new System.Windows.Application();
        var window = new BetterGenshinImpact.View.CaptureTestWindow
        {
            Width = 180, Height = 120, Left = 0, Top = 0, ShowActivated = false
        };
        var image = (System.Windows.Controls.Image)window.FindName("DisplayCaptureResultImage");
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        var watch = Stopwatch.StartNew();
        bool valid = false;
        timer.Tick += (_, _) =>
        {
            if (image.Source is System.Windows.Media.Imaging.WriteableBitmap bitmap && bitmap.PixelHeight > 0)
            {
                User32.GetClientRect(hwnd, out var rect);
                valid = bitmap.PixelWidth == rect.Width && bitmap.PixelHeight == rect.Height;
            }
            if (valid || watch.Elapsed > TimeSpan.FromSeconds(10)) window.Close();
        };
        window.StartCapture(hwnd.DangerousGetHandle(), mode);
        timer.Start();
        app.Run(window);
        timer.Stop();
        if (!valid) throw new InvalidDataException("WPF preview did not display a client-sized frame.");
        Console.WriteLine($"PASS WPF capture-test window and {mode} preview.");
    }

    /// <summary>通过产品的 OCR、YOLO 加载器和随包实机样例验证 CPU 后端。</summary>
    private static void VerifyModels()
    {
        var factory = new BgiOnnxSessionFactory(NullLogger<BgiOnnxFactory>.Instance, ResolvedInferenceRuntime.Cpu(2));
        using var ocr = new PpOcrV6Service(factory);
        using var temp = new System.CodeDom.Compiler.TempFileCollection();
        var unicodePath = Path.Combine(Path.GetTempPath(), $"原神-{Guid.NewGuid():N}.png");
        temp.AddFile(unicodePath, false);
        File.Copy(PaddleOcrService.PaddleOcrModelType.TestImagePath, unicodePath);
        using var sample = new Mat(unicodePath);
        if (sample.Empty()) throw new InvalidDataException("OpenCV could not open a Unicode asset path.");
        Console.WriteLine("PASS OpenCV Unicode asset path.");
        var result = ocr.Ocr(sample);
        if (!result.Contains("每日委托")) throw new InvalidDataException($"Missing daily commission text in OCR result: {result}");
        Console.WriteLine($"PASS OCR: {result}");
        using var tree = factory.CreateYoloPredictor(BgiOnnxModel.BgiTree);
        using var image = Image.Load<Rgb24>(InferenceTestImages.DomainTreePath);
        if (!tree.Detect(image).Any()) throw new InvalidDataException("No tree detected in the bundled sample.");
        Console.WriteLine("PASS YOLO: petrified tree detected.");
        using var engine = new V8ScriptEngine(V8ScriptEngineFlags.UseCaseInsensitiveMemberBinding | V8ScriptEngineFlags.EnableTaskPromiseConversion);
        engine.AddHostObject("fixture", new[] { 2, 3, 5 });
        if (!Equals(engine.Evaluate("fixture[0] + fixture[1] + fixture[2]"), 10))
            throw new InvalidDataException("ClearScript V8 could not read the .NET host object.");
        Console.WriteLine("PASS ClearScript V8 and .NET host bindings.");
    }
}
