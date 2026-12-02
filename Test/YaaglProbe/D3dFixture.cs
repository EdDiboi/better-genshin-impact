using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using Device = SharpDX.Direct3D11.Device;

namespace YaaglProbe;

/// <summary>通过实际 D3D11 交换链绘制测试图案，覆盖 YAAGL 使用的 Metal 渲染路径。</summary>
internal sealed class D3dFixture : IDisposable
{
    private readonly Device _device;
    private readonly SwapChain _chain;
    private Size _size;
    private Color _color;
    private int[] _pixels = [];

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
        if (size.Width < 40 || size.Height < 24) return;
        if (size != _size)
        {
            _chain.ResizeBuffers(2, size.Width, size.Height, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
            _size = size;
            _pixels = [];
        }
        if (_pixels.Length == 0 || _color != color)
        {
            _color = color;
            _pixels = new int[checked(size.Width * size.Height)];
            Array.Fill(_pixels, color.ToArgb());
            for (int y = 0; y < 24; y++) Array.Fill(_pixels, Color.Blue.ToArgb(), y * size.Width, 40);
            for (int y = size.Height - 16; y < size.Height; y++) Array.Fill(_pixels, Color.Lime.ToArgb(), (y + 1) * size.Width - 16, 16);
        }
        using var buffer = _chain.GetBackBuffer<Texture2D>(0);
        _device.ImmediateContext.UpdateSubresource(_pixels, buffer, 0, size.Width * 4);
        if (checkPixels) CheckBackBuffer(buffer);
        _chain.Present(0, PresentFlags.None);
    }

    /// <summary>不申请录屏权限时，通过 D3D 暂存纹理验证同一交换链的读回、通道与行距。</summary>
    private void CheckBackBuffer(Texture2D buffer)
    {
        var desc = buffer.Description;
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
            int Read(int x, int y) => Marshal.ReadInt32(data.DataPointer, y * data.RowPitch + x * 4);
            if (Read(2, 2) != Color.Blue.ToArgb() || Read(desc.Width - 2, desc.Height - 2) != Color.Lime.ToArgb()
                || Read(100, 100) != _color.ToArgb()) throw new InvalidDataException("Unexpected D3D11 back-buffer pixels.");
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
        graphics.Draw(form.ClientSize, Color.Blue, true);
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
