using System.Diagnostics;
using System.Drawing;
using System.IO;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.OCR.Paddle;
using BetterGenshinImpact.Core.Recognition.ONNX;
using BetterGenshinImpact.GameTask;
using Fischless.GameCapture;
using Fischless.WindowsInput;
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
            switch (args.SingleOrDefault())
            {
                case "--window": RunWindow(); break;
                case "--verify": VerifyWindow(CaptureModes.MacWindow); VerifyModels(); break;
                case "--gdi": VerifyWindow(CaptureModes.BitBlt); break;
                case "--transport": FixtureTransport.Verify(Title, () => VerifyWindow(CaptureModes.MacWindow)); break;
                case "--models": VerifyModels(); break;
                default: return 2;
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    /// <summary>测试通过实际输入事件改变像素，并在鼠标命中后移动和调整窗口大小。</summary>
    private static void RunWindow()
    {
        using var form = new Form { Text = Title, StartPosition = FormStartPosition.Manual,
            Location = new System.Drawing.Point(60, 50), ClientSize = new Size(800, 450), KeyPreview = true };
        Color state = Color.Red;
        form.Paint += (_, e) =>
        {
            e.Graphics.Clear(state);
            e.Graphics.FillRectangle(Brushes.Blue, 0, 0, 40, 24);
            e.Graphics.FillRectangle(Brushes.Lime, form.ClientSize.Width - 16, form.ClientSize.Height - 16, 16, 16);
        };
        form.KeyDown += (_, e) => { if (e.KeyCode == Keys.F8) { state = Color.Lime; form.Invalidate(); } };
        form.MouseClick += (_, e) =>
        {
            if (state != Color.Lime || Math.Abs(e.X - 230) > 3 || Math.Abs(e.Y - 160) > 3) return;
            form.Location = new System.Drawing.Point(140, 100);
            form.ClientSize = new Size(960, 540);
            state = Color.Blue;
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
        nint hwnd = SystemControl.FindHandleByProcessName("YaaglProbe");
        if (hwnd == 0 || hwnd != (nint)User32.FindWindow(null, Title))
            throw new InvalidOperationException("Cannot resolve the fixture by process and window title.");
        SystemControl.ActivateWindow(hwnd);
        using var capture = GameCaptureFactory.Create(mode);
        capture.Start(hwnd, new() { ["autoFixWin11BitBlt"] = false });
        var input = new InputSimulator();
        WaitForColor(2, 800);
        EnsureForeground();
        input.Keyboard.KeyPress(User32.VK.VK_F8);
        WaitForColor(1, 800);
        EnsureForeground();
        POINT origin = default;
        if (!User32.ClientToScreen(hwnd, ref origin)) throw new InvalidOperationException("ClientToScreen failed.");
        var screen = Screen.PrimaryScreen!.Bounds;
        input.Mouse.MoveMouseTo((origin.X + 230.5) * 65536 / screen.Width, (origin.Y + 160.5) * 65536 / screen.Height);
        Thread.Sleep(60);
        EnsureForeground();
        input.Mouse.LeftButtonClick();
        WaitForColor(0, 960);
        Console.WriteLine($"PASS {mode}: process discovery, BGR, client bounds, key, click, move and resize.");

        void EnsureForeground()
        {
            if ((nint)User32.GetForegroundWindow() != hwnd) throw new InvalidOperationException("Fixture lost focus.");
        }

        void WaitForColor(int channel, int width)
        {
            bool Matches(Vec3b pixel, int dominant) => pixel[dominant] > 235 &&
                pixel[(dominant + 1) % 3] < 20 && pixel[(dominant + 2) % 3] < 20;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(10))
            {
                using var frame = capture.Capture();
                if (frame != null && frame.Frame.Width == width && frame.Frame.Height == width * 9 / 16 &&
                    frame.Frame.Type() == MatType.CV_8UC3 && Matches(frame.Frame.At<Vec3b>(100, 100), channel) &&
                    Matches(frame.Frame.At<Vec3b>(3, 3), 0) && Matches(frame.Frame.At<Vec3b>(frame.Frame.Height - 3, width - 3), 1))
                {
                    POINT at = default;
                    if (!User32.ClientToScreen(hwnd, ref at)) throw new InvalidOperationException("Fixture disappeared.");
                    if (mode == CaptureModes.MacWindow && (frame.CaptureRect?.Left != at.X || frame.CaptureRect?.Top != at.Y))
                        throw new InvalidDataException("Incorrect frame origin.");
                    return;
                }
                Thread.Sleep(35);
            }
            throw new InvalidDataException($"Missing expected color channel {channel} at client width {width}.");
        }
    }

    /// <summary>通过产品的 OCR、YOLO 加载器和随包实机样例验证 CPU 后端。</summary>
    private static void VerifyModels()
    {
        var factory = new BgiOnnxSessionFactory(NullLogger<BgiOnnxFactory>.Instance, ResolvedInferenceRuntime.Cpu(2));
        using var ocr = new PpOcrV6Service(factory);
        using var sample = new Mat(PaddleOcrService.PaddleOcrModelType.TestImagePath);
        var result = ocr.Ocr(sample);
        if (string.IsNullOrWhiteSpace(result)) throw new InvalidDataException("Empty OCR result.");
        Console.WriteLine($"PASS OCR: {result}");
        using var tree = factory.CreateYoloPredictor(BgiOnnxModel.BgiTree);
        using var image = Image.Load<Rgb24>(InferenceTestImages.DomainTreePath);
        if (!tree.Detect(image).Any()) throw new InvalidDataException("No tree detected in the bundled sample.");
        Console.WriteLine("PASS YOLO: petrified tree detected.");
    }
}
