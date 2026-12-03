using System;
using System.Drawing;
using Fischless.GameCapture.MacOS;
using Vanara.PInvoke;
using static Vanara.PInvoke.Gdi32;

namespace BetterGenshinImpact.Helpers
{
    public class PrimaryScreen
    {
        /// <summary>
        /// 获取屏幕分辨率当前物理大小
        /// </summary>
        public static Size WorkingArea
        {
            get
            {
                // Wine 的 Retina 模式会再次缩放 GDI 分辨率。SendInput 依照主显示器的 Win32 坐标归一化。
                if (MacWindowCapture.IsAvailable)
                    return new Size(User32.GetSystemMetrics(User32.SystemMetric.SM_CXSCREEN),
                        User32.GetSystemMetrics(User32.SystemMetric.SM_CYSCREEN));

                var hdc = User32.GetDC(IntPtr.Zero);
                var size = new Size
                {
                    Width = Gdi32.GetDeviceCaps(hdc, DeviceCap.HORZRES),
                    Height = Gdi32.GetDeviceCaps(hdc, DeviceCap.VERTRES)
                };
                User32.ReleaseDC(IntPtr.Zero, hdc);
                return size;
            }
        }
    }

}
