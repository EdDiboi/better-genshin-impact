using System;
using System.Runtime.InteropServices;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// 为 libgit2 的网络读写设置超时。
/// Wine 中服务器关闭连接后，libgit2 的套接字读取可能一直等待，脚本仓库更新卡住且界面按钮保持禁用；超时后更新报错，下次再试。
/// </summary>
internal static class MacGitTimeouts
{
    // libgit2 1.7 起的 git_libgit2_opt_t 取值。
    private const int SetServerConnectTimeout = 39;
    private const int SetServerTimeout = 41;
    private const int GetServerTimeout = 42;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SetOption(int option, int value);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetOption(int option, out int value);

    public static void Apply(int connectMilliseconds = 15_000, int readMilliseconds = 60_000)
    {
        try
        {
            // LibGit2Sharp 在内部常量中记录随包附带的 git2-*.dll 名称，读取版本时会加载它。
            _ = LibGit2Sharp.GlobalSettings.Version;
            var name = typeof(LibGit2Sharp.Repository).Assembly.GetType("LibGit2Sharp.Core.NativeDllName")
                ?.GetField("Name", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?.GetValue(null) as string;
            if (name == null || !NativeLibrary.TryLoad(name, typeof(LibGit2Sharp.Repository).Assembly, null, out var library))
            {
                Report($"找不到 libgit2 运行库：{name}");
                return;
            }

            var export = NativeLibrary.GetExport(library, "git_libgit2_opts");
            var set = Marshal.GetDelegateForFunctionPointer<SetOption>(export);
            var get = Marshal.GetDelegateForFunctionPointer<GetOption>(export);
            if (set(SetServerConnectTimeout, connectMilliseconds) != 0 || set(SetServerTimeout, readMilliseconds) != 0
                || get(GetServerTimeout, out var applied) != 0 || applied != readMilliseconds)
            {
                Report("libgit2 不支持网络超时设置");
                return;
            }

            Report($"libgit2 网络超时：连接 {connectMilliseconds} ms，读写 {applied} ms");
        }
        catch (Exception e)
        {
            Report($"设置 libgit2 网络超时失败：{e.Message}");
        }
    }

    /// <summary>启动配置早于日志初始化，稍后再写入日志。</summary>
    private static void Report(string message) =>
        _ = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => Serilog.Log.Information(message));
}
