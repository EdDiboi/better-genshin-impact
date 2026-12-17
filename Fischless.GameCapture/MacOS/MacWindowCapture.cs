using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using OpenCvSharp;
using Vanara.PInvoke;

namespace Fischless.GameCapture.MacOS;

/// <summary>从 YAAGL 配套程序的 ScreenCaptureKit 会话读取指定游戏窗口的 BGRA 帧。</summary>
public sealed class MacWindowCapture : IGameCapture
{
    /// <summary>配套程序仅在新启动的 BetterGI 进程中设置连接参数。</summary>
    public static bool IsAvailable => Environment.GetEnvironmentVariable("BETTERGI_MAC_TOKEN") is { Length: 32 };

    // 截图测试、调度器和关闭操作可能来自不同线程。
    private readonly object _gate = new();
    private TcpClient? _client;
    private nint _window;

    /// <summary>连续没有帧超过该时长（毫秒）后丢弃连接，下次截图重新连接，配套程序会重建捕获流。</summary>
    private const long NoFrameReconnectMilliseconds = 3000;

    /// <summary>本轮连续没有帧的起始时刻（Environment.TickCount64），0 表示最近一次截图成功。</summary>
    private long _noFrameSince;

    /// <summary>是否已绑定游戏窗口。</summary>
    public bool IsCapturing => _window != 0;

    /// <summary>原神客户端窗口可能使用的标题。</summary>
    private static readonly string[] GameTitles = ["Genshin Impact", "原神", "YuanShen"];

    /// <summary>控制连接的首个请求字（"CTRL"），用于与截图请求区分。</summary>
    public const uint ControlMagic = 0x4C525443;

    /// <summary>判断 Win32 窗口标题是否属于原神，或是配套程序自检使用的测试窗口。</summary>
    public static bool IsGameTitle(string title) =>
        title.Length > 0 && (GameTitles.Contains(title) || title == Environment.GetEnvironmentVariable("BETTERGI_MAC_TITLE"));

    /// <summary>确认所选窗口是原神窗口，再建立本机连接。</summary>
    public void Start(nint hWnd, Dictionary<string, object>? settings = null)
    {
        lock (_gate)
        {
            Stop();
            var title = new StringBuilder(512);
            User32.GetWindowText(hWnd, title, title.Capacity);
            // 游戏启动后会把标题从 Genshin Impact 改成当前语言的名称，只需确认它是原神窗口。
            if (!IsGameTitle(title.ToString()))
                throw new InvalidOperationException("The selected Wine window does not match the game window in BetterGI for YAAGL.");
            _client = Connect();
            _window = hWnd;
        }
    }

    /// <summary>在回环接口验证本次启动的临时令牌。</summary>
    public static TcpClient Connect()
    {
        var token = Environment.GetEnvironmentVariable("BETTERGI_MAC_TOKEN");
        if (token?.Length != 32 || !ushort.TryParse(Environment.GetEnvironmentVariable("BETTERGI_MAC_PORT"), out var port) || port == 0)
            throw new InvalidOperationException("Launch BetterGI using BetterGI for YAAGL.");
        var client = new TcpClient { NoDelay = true, ReceiveTimeout = 5000, SendTimeout = 5000 };
        try
        {
            client.Connect(IPAddress.Loopback, port);
            var stream = client.GetStream();
            stream.Write(Encoding.ASCII.GetBytes(token));
            if (stream.ReadByte() != 2)
                throw new IOException("The macOS capture session rejected this connection.");
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>获取客户区的物理像素，转换为识别引擎使用的 BGR 格式。</summary>
    public unsafe GameCaptureFrame? Capture()
    {
        lock (_gate)
        {
            if (!IsCapturing) return null;
            // 最小化等本地判断不重连：只有伴侣程序连续不给画面时才断开重连
            if (User32.IsIconic(_window) || !User32.GetClientRect(_window, out var clientRect)
                || !User32.GetWindowRect(_window, out var frame))
                return null;
            POINT origin = default;
            if (!User32.ClientToScreen(_window, ref origin)) return null;
            int width = clientRect.Width, height = clientRect.Height;
            int x = origin.X - frame.Left, y = origin.Y - frame.Top;
            if (width <= 0 || height <= 0 || x < 0 || y < 0 || frame.Width > 8192 || frame.Height > 8192
                || width > frame.Width - x || height > frame.Height - y || (long)frame.Width * frame.Height > 33554432)
                return null;
            try
            {
                _client ??= Connect();
                var stream = _client.GetStream();
                int screenWidth = User32.GetSystemMetrics(User32.SystemMetric.SM_CXSCREEN);
                int screenHeight = User32.GetSystemMetrics(User32.SystemMetric.SM_CYSCREEN);
                Span<byte> request = stackalloc byte[40];
                int i = 0;
                foreach (int value in (ReadOnlySpan<int>)[frame.Width, frame.Height, x, y, width, height, origin.X, origin.Y, screenWidth, screenHeight])
                {
                    BinaryPrimitives.WriteInt32LittleEndian(request[i..], value);
                    i += 4;
                }
                stream.Write(request);
                Span<byte> header = stackalloc byte[4];
                stream.ReadExactly(header);
                var count = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (count == 0) return NoFrame(); // 新会话或大小改变后等待首帧
                if (count != checked(width * height * 4)) throw new InvalidDataException("Invalid macOS frame length.");
                using var bgra = new Mat(height, width, MatType.CV_8UC4);
                stream.ReadExactly(new Span<byte>((void*)bgra.Data, count));
                var bgr = bgra.CvtColor(ColorConversionCodes.BGRA2BGR);
                _noFrameSince = 0;
                return new GameCaptureFrame(bgr, new RECT(origin.X, origin.Y, origin.X + width, origin.Y + height));
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException)
            {
                // 帧长度异常时流中还残留未读数据，同样需要丢弃连接
                DropClient();
                throw;
            }
        }
    }

    /// <summary>
    /// 记录本次没有帧。连续超过 <see cref="NoFrameReconnectMilliseconds"/> 时丢弃连接，
    /// 使下次截图重新连接（配套程序的捕获流被重置、显示器变化后可自行恢复）。调用方需持有 _gate。
    /// </summary>
    private GameCaptureFrame? NoFrame()
    {
        var now = Environment.TickCount64;
        if (_noFrameSince == 0)
        {
            _noFrameSince = now;
        }
        else if (now - _noFrameSince > NoFrameReconnectMilliseconds)
        {
            // 重新计时：重连后的新会话需要时间产生首帧，避免每次截图都重连
            DropClient();
        }

        return null;
    }

    /// <summary>释放当前连接并清除无帧计时，下次截图时重新连接。调用方需持有 _gate。</summary>
    private void DropClient()
    {
        _client?.Dispose();
        _client = null;
        _noFrameSince = 0;
    }

    /// <summary>断开会话，宿主收到 EOF 后释放捕获流。</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _window = 0;
            DropClient();
        }
    }

    /// <summary>释放连接。</summary>
    public void Dispose() => Stop();
}
