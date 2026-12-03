namespace Fischless.GameCapture;

public static class CaptureModeExtensions
{
    public static CaptureModes ToCaptureMode(this string modeName)
    {
        // 自动启动任务可能早于主页初始化，旧 Windows 配置也应选择可用的截图后端。
        if (MacOS.MacWindowCapture.IsAvailable)
            return Enum.TryParse<CaptureModes>(modeName, out var configured) && configured == CaptureModes.BitBlt
                ? CaptureModes.BitBlt : CaptureModes.MacWindow;
        var mode = Enum.Parse<CaptureModes>(modeName);
        return mode == CaptureModes.MacWindow ? CaptureModes.BitBlt : mode;
    }
}
