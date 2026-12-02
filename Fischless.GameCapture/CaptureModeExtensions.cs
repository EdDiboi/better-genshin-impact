namespace Fischless.GameCapture;

public static class CaptureModeExtensions
{
    public static CaptureModes ToCaptureMode(this string modeName)
    {
        var mode = Enum.Parse<CaptureModes>(modeName);
        return mode == CaptureModes.MacWindow && !MacOS.MacWindowCapture.IsAvailable ? CaptureModes.BitBlt : mode;
    }
}