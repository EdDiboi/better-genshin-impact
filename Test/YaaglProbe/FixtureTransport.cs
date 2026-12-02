using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Vanara.PInvoke;

namespace YaaglProbe;

/// <summary>用真实 Win32 测试窗口提供帧，供没有 ScreenCaptureKit 的 Wine/Windows CI 验证生产客户端。</summary>
internal static class FixtureTransport
{
    /// <summary>建立临时回环会话，读取生产协议并检查客户端裁剪请求。</summary>
    public static void Verify(string title, Action verify)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var token = Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable("BETTERGI_MAC_PORT", ((IPEndPoint)listener.LocalEndpoint).Port.ToString());
        Environment.SetEnvironmentVariable("BETTERGI_MAC_TITLE", title);
        Environment.SetEnvironmentVariable("BETTERGI_MAC_TOKEN", token);
        var worker = Task.Run(() =>
        {
            using var peer = listener.AcceptTcpClient();
            var stream = peer.GetStream();
            var supplied = new byte[32];
            stream.ReadExactly(supplied);
            if (Encoding.ASCII.GetString(supplied) != token) throw new InvalidDataException("Unexpected session token.");
            stream.WriteByte(2);
            var request = new byte[40];
            while (stream.Read(request, 0, 1) == 1)
            {
                stream.ReadExactly(request.AsSpan(1));
                int Field(int i) => BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(i * 4));
                var hwnd = User32.FindWindow(null, title);
                User32.GetWindowRect(hwnd, out var outer);
                User32.GetClientRect(hwnd, out var client);
                POINT origin = default;
                User32.ClientToScreen(hwnd, ref origin);
                if (Field(0) != outer.Width || Field(1) != outer.Height || Field(2) + outer.Left != origin.X ||
                    Field(3) + outer.Top != origin.Y || Field(4) != client.Width || Field(5) != client.Height ||
                    Field(6) != origin.X || Field(7) != origin.Y || Field(8) != Screen.PrimaryScreen!.Bounds.Width ||
                    Field(9) != Screen.PrimaryScreen.Bounds.Height)
                    throw new InvalidDataException("Capture request and visible fixture geometry disagree.");
                using var bitmap = new Bitmap(client.Width, client.Height, PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(bitmap))
                    graphics.CopyFromScreen(origin.X, origin.Y, 0, 0, bitmap.Size);
                var region = new Rectangle(Point.Empty, bitmap.Size);
                var bits = bitmap.LockBits(region, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                var bytes = new byte[bitmap.Width * bitmap.Height * 4];
                try { Marshal.Copy(bits.Scan0, bytes, 0, bytes.Length); }
                finally { bitmap.UnlockBits(bits); }
                var header = BitConverter.GetBytes(bytes.Length);
                stream.WriteByte(header[0]);
                stream.Write(header.AsSpan(1));
                stream.Write(bytes);
            }
        });
        verify();
        worker.GetAwaiter().GetResult();
    }
}
