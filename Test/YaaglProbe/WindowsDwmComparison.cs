using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using Fischless.GameCapture.DwmSharedSurface;
using OpenCvSharp;
using Vanara.PInvoke;
using Size = System.Drawing.Size;

namespace YaaglProbe;

/// <summary>对同一个合成窗口对比移植前后的独立 DWM 截图库。</summary>
internal static class WindowsDwmComparison
{
    /// <summary>检查两个版本的实际客户区像素，并与窗口原点及边缘标记进行核对。</summary>
    internal static void Verify(nint window)
    {
        string baselineFile = Environment.GetEnvironmentVariable("DWM_BASELINE_DLL") ?? throw new InvalidOperationException();
        var baselineContext = new AssemblyLoadContext("PrePortCapture");
        var baseline = baselineContext.LoadFromAssemblyPath(baselineFile);
        Type type = typeof(SharedSurfaceCapture);
        Console.WriteLine($"Pre-port module {baseline.ManifestModule.ModuleVersionId}, port module {type.Assembly.ManifestModule.ModuleVersionId}.");
        if (baseline.ManifestModule.ModuleVersionId == type.Assembly.ManifestModule.ModuleVersionId)
            throw new InvalidOperationException("Expected independent pre-port and port builds.");
        User32.GetClientRect(window, out var client);
        User32.GetWindowRect(window, out var outer);
        POINT origin = default;
        if (!User32.ClientToScreen(window, ref origin)) throw new InvalidOperationException("Synthetic window missing.");
        Console.WriteLine($"Window {outer.Left},{outer.Top} {outer.Width}x{outer.Height}. Client {origin.X},{origin.Y} {client.Width}x{client.Height}.");
        using var prePort = Capture(baseline.GetType(type.FullName!, true)!, window);
        using var port = Capture(type, window);
        var size = new Size(client.Width, client.Height);
        string preReport = Measurements(prePort, size);
        string portReport = Measurements(port, size);
        Console.WriteLine("Pre-port " + preReport);
        Console.WriteLine("Port " + portReport);
        if (preReport != portReport) throw new InvalidDataException("The port and pre-port native captures differ.");
        Console.WriteLine("PASS independent pre-port and port DWM measurements agree.");
    }

    /// <summary>调用指定版本真实后端并保留抓到的帧，以便释放捕获会话后对比。</summary>
    private static Mat Capture(Type type, nint window)
    {
        using var backend = (IDisposable)Activator.CreateInstance(type)!;
        type.GetMethod("Start")!.Invoke(backend, [window, new Dictionary<string, object>()]);
        var capture = type.GetMethod("Capture", Type.EmptyTypes)!;
        for (int i = 0; i < 50; i++)
        {
            using var frame = (IDisposable?)capture.Invoke(backend, null);
            if (frame != null)
            {
                var mat = (Mat)frame.GetType().GetProperty("Frame")!.GetValue(frame)!;
                if (!mat.Empty()) return mat.Clone();
            }
            Thread.Sleep(100);
        }
        return new Mat();
    }

    /// <summary>比较四边的彩色标记，同时测出边框裁切的像素偏移。</summary>
    private static string Measurements(Mat frame, Size size)
    {
        if (frame.Empty()) return "received no frame";
        if (frame.Width != size.Width || frame.Height != size.Height || frame.Type() != MatType.CV_8UC3)
            return $"frame {frame.Width}x{frame.Height} {frame.Type()}";
        var samples = FixturePattern.Samples(size, Color.Red, 0).ToArray();
        string first = "none";
        int exact = 0;
        foreach (var (x, y, color) in samples)
        {
            var pixel = frame.At<Vec3b>(y, x);
            if (Matches(pixel, color)) exact++;
            else if (first == "none") first = $"{x},{y} expected {color.Name}, observed BGR {pixel}";
        }
        var offsets = new List<string>();
        for (int dx = -8; dx <= 8; dx++)
            for (int dy = -8; dy <= 8; dy++)
            {
                var visible = samples.Where(p => p.X+dx >= 0 && p.X+dx < size.Width && p.Y+dy >= 0 && p.Y+dy < size.Height).ToArray();
                if (visible.Length >= 17 && visible.All(p => Matches(frame.At<Vec3b>(p.Y+dy,p.X+dx),p.Color)))
                    offsets.Add($"({dx},{dy})");
            }
        return $"frame {size.Width}x{size.Height}, exact samples {exact}/{samples.Length}, first mismatch {first}, matching displacement {string.Join(", ",offsets)}";
    }

    /// <summary>按通道容差识别合成图案的纯色。</summary>
    private static bool Matches(Vec3b p, Color c) => Math.Abs(p[0]-c.B)<20 && Math.Abs(p[1]-c.G)<20 && Math.Abs(p[2]-c.R)<20;
}
