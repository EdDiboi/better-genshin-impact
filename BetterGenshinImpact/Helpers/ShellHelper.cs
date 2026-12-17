using System;
using System.Diagnostics;
using System.IO;
using Fischless.GameCapture.MacOS;

namespace BetterGenshinImpact.Helpers;

/// <summary>
/// 打开目录、定位文件、用系统默认程序打开链接。
/// Windows 上使用资源管理器；macOS（Wine + YAAGL 配套环境）上交给 winebrowser，由本机的访达或默认浏览器打开
/// </summary>
public static class ShellHelper
{
    /// <summary>
    /// 打开目录。失败时抛出异常，由调用方处理
    /// </summary>
    public static void OpenFolder(string path)
    {
        if (MacWindowCapture.IsAvailable)
        {
            OpenWithMacDefaultApp(new Uri(Path.GetFullPath(path)));
            return;
        }

        // 去掉末尾的目录分隔符，避免引号前的反斜杠影响命令行解析（根目录保留不变）
        var folder = Path.TrimEndingDirectorySeparator(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true })?.Dispose();
    }

    /// <summary>
    /// 打开文件所在目录并选中该文件；macOS 上只打开所在目录。失败时抛出异常，由调用方处理
    /// </summary>
    public static void SelectFile(string filePath)
    {
        if (MacWindowCapture.IsAvailable)
        {
            var fullPath = Path.GetFullPath(filePath);
            var folder = Path.GetDirectoryName(fullPath) ?? fullPath;
            OpenWithMacDefaultApp(new Uri(folder));
            return;
        }

        Process.Start("explorer.exe", $"/select,\"{filePath}\"")?.Dispose();
    }

    /// <summary>
    /// macOS 上用本机默认程序打开链接或文件：file 链接由 Wine 转为本机路径，目录用访达打开，网页用默认浏览器打开。
    /// 仅在 YAAGL 配套环境下调用
    /// </summary>
    public static void OpenWithMacDefaultApp(Uri uri)
    {
        var startInfo = new ProcessStartInfo("winebrowser.exe") { UseShellExecute = false };
        startInfo.ArgumentList.Add(uri.AbsoluteUri);
        Process.Start(startInfo)?.Dispose();
    }
}
