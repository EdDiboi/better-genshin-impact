using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;

namespace YaaglProbe;

/// <summary>在客户区四条直边上绘制标记，避开 macOS 合成时裁掉的圆角。</summary>
internal static class FixturePattern
{
    /// <summary>不同颜色和位置分别标识上、下、左、右边，固定像素宽度可验证截图缩放。</summary>
    public static (Rectangle Bounds, Color Color)[] Markers(Size size) =>
    [
        (new Rectangle(size.Width / 3, 0, 40, 24), Color.Blue),
        (new Rectangle(size.Width * 2 / 3, size.Height - 24, 40, 24), Color.Cyan),
        (new Rectangle(0, size.Height / 3, 24, 40), Color.Magenta),
        (new Rectangle(size.Width - 24, size.Height * 2 / 3, 24, 40), Color.Yellow)
    ];

    /// <summary>沿标记的水平和垂直中线检查边界内外；暂存纹理可精确到最后一个像素，合成帧允许重采样。</summary>
    public static IEnumerable<(int X, int Y, Color Color)> Samples(Size size, Color background, int inset)
    {
        yield return (size.Width / 2, size.Height / 2, background);
        foreach (var (rect, color) in Markers(size))
        {
            int x = rect.Left + rect.Width / 2, y = rect.Top + rect.Height / 2;
            yield return (rect.Left + inset, y, color);
            yield return (rect.Right - 1 - inset, y, color);
            yield return (x, rect.Top + inset, color);
            yield return (x, rect.Bottom - 1 - inset, color);
            if (rect.Left > 0) yield return (rect.Left - 1 - inset, y, background);
            if (rect.Right < size.Width) yield return (rect.Right + inset, y, background);
            if (rect.Top > 0) yield return (x, rect.Top - 1 - inset, background);
            if (rect.Bottom < size.Height) yield return (x, rect.Bottom + inset, background);
        }
    }
}

/// <summary>通过实际 D3D11 交换链绘制测试图案，覆盖 YAAGL 使用的 Metal 渲染路径。</summary>
internal sealed class D3dFixture : IDisposable
{
    private readonly Device _device;
    private readonly SwapChain _chain;
    private Size _size;
    private Color _color;
    private int[] _pixels = [];
    private int _drawNumber;
    private static readonly bool TraceStaging = Environment.GetEnvironmentVariable("BETTERGI_QA_STAGING") == "1";
    internal static void Trace(string message) => Console.WriteLine($"{DateTime.UtcNow:O} QA producer {message}");

    /// <summary>创建与游戏相同类型的窗口化 D3D11 输出目标。</summary>
    public D3dFixture(Form window)
    {
        _size = window.ClientSize;
        var description = new SwapChainDescription
        {
            ModeDescription = new ModeDescription(_size.Width, _size.Height, new Rational(60, 1), Format.B8G8R8A8_UNorm),
            SampleDescription = new SampleDescription(1, 0), Usage = Usage.RenderTargetOutput,
            BufferCount = 2, OutputHandle = window.Handle, IsWindowed = true, SwapEffect = SwapEffect.Discard
        };
        Device.CreateWithSwapChain(DriverType.Hardware, DeviceCreationFlags.BgraSupport, description, out _device, out _chain);
    }

    /// <summary>在原生交换链上呈现边缘标记与输入状态，窗口变化时重建对应大小的缓冲区。</summary>
    public void Draw(Size size, Color color, bool checkPixels = false)
    {
        if (size.Width < 120 || size.Height < 120) return;
        int number = ++_drawNumber;
        bool changed = _size != size || _pixels.Length == 0 || _color != color;
        bool trace = changed || number % 30 == 0;
        if (trace) Trace($"timer Draw #{number} {size.Width}x{size.Height}, {color.Name}, changed={changed}");
        if (size != _size)
        {
            Trace($"ResizeBuffers enter #{number} {_size} -> {size}.");
            _chain.ResizeBuffers(2, size.Width, size.Height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
            Trace($"ResizeBuffers returned #{number} ({size}).");
            _size = size;
            _pixels = [];
        }
        if (_pixels.Length == 0 || _color != color)
        {
            _color = color;
            _pixels = new int[checked(size.Width * size.Height)];
            Array.Fill(_pixels, color.ToArgb());
            foreach (var (rect, markerColor) in FixturePattern.Markers(size))
                for (int y = rect.Top; y < rect.Bottom; y++)
                    Array.Fill(_pixels, markerColor.ToArgb(), y * size.Width + rect.Left, rect.Width);
        }
        if (trace) Trace($"GetBackBuffer #{number}.");
        using var buffer = _chain.GetBackBuffer<Texture2D>(0);
        if (trace) Trace($"UpdateSubresource #{number}, dimensions {buffer.Description.Width}x{buffer.Description.Height}.");
        _device.ImmediateContext.UpdateSubresource(_pixels, buffer, 0, size.Width * 4);
        if (checkPixels || changed && TraceStaging)
        {
            Trace($"CheckBackBuffer enter #{number}, {size}, {color.Name}.");
            CheckBackBuffer(buffer);
            Trace($"CheckBackBuffer passed #{number}.");
        }
        if (trace) Trace($"Present enter #{number}.");
        var result = _chain.Present(0, PresentFlags.None);
        if (trace || result.Code != 0) Trace($"Present returned #{number}, HRESULT 0x{result.Code:X8}.");
    }

    /// <summary>不申请录屏权限时，通过 D3D 暂存纹理验证同一交换链的读回、通道与行距。</summary>
    private void CheckBackBuffer(Texture2D buffer)
    {
        var desc = buffer.Description;
        if (desc.Width != _size.Width || desc.Height != _size.Height)
            throw new InvalidDataException($"Expected {_size} D3D11 back buffer, read {desc.Width}x{desc.Height}.");
        desc.Usage = ResourceUsage.Staging;
        desc.BindFlags = BindFlags.None;
        desc.OptionFlags = ResourceOptionFlags.None;
        desc.CpuAccessFlags = CpuAccessFlags.Read;
        using var staging = new Texture2D(_device, desc);
        var context = _device.ImmediateContext;
        context.CopyResource(buffer, staging);
        var data = context.MapSubresource(staging, 0, MapMode.Read, SharpDX.Direct3D11.MapFlags.None);
        try
        {
            foreach (var (x, y, expected) in FixturePattern.Samples(_size, _color, 0))
            {
                int actual = Marshal.ReadInt32(data.DataPointer, y * data.RowPitch + x * 4);
                if (actual != expected.ToArgb())
                    throw new InvalidDataException($"D3D11 back buffer at {x},{y}: expected {expected.Name}, read {actual:X8}.");
            }
        }
        finally { context.UnmapSubresource(staging, 0); }
    }

    /// <summary>实际创建并调整窗口交换链，验证显示前的像素数据。</summary>
    public static void VerifyPresentation()
    {
        using var form = new Form { Text = "BetterGI D3D11 presentation test", ClientSize = new Size(800, 450) };
        form.Show();
        Application.DoEvents();
        using var graphics = new D3dFixture(form);
        graphics.Draw(form.ClientSize, Color.Red, true);
        form.ClientSize = new Size(960, 540);
        Application.DoEvents();
        graphics.Draw(form.ClientSize, Color.Lime, true);
        Console.WriteLine("PASS D3D11 swap chain, back-buffer readback, present and resize.");
    }

    /// <summary>在退出测试窗口时释放交换链和设备。</summary>
    public void Dispose()
    {
        _chain.Dispose();
        _device.ImmediateContext.Dispose();
        _device.Dispose();
    }
}
