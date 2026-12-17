using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.View.Windows;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Platform.Wine;

/// <summary>
/// YAAGL 配套包的更新：从配套包所属仓库的 Release 获取最新构建。下载与替换由原生宿主完成，
/// 宿主只替换程序文件，User、Data、Plugins、Repos 与 log 文件夹保持不变。
/// </summary>
internal static class MacPackageUpdater
{
    /// <summary>Release 标签前缀，后接 CI 构建号。</summary>
    private const string TagPrefix = "yaagl-build-";

    /// <summary>Release 中的安装包文件名。</summary>
    private const string AssetName = "BetterGI-YAAGL-arm64.zip";

    /// <summary>宿主读取的更新请求文件，位于程序目录。</summary>
    private const string RequestFile = "yaagl-update.txt";

    /// <summary>自动检查时不再提示的构建号。</summary>
    private const string SkipFile = @"User\yaagl-update-skip.txt";

    public static async Task CheckAsync(UpdateOption option, IHttpClientFactory httpClientFactory, ILogger logger)
    {
        var manual = option.Trigger == UpdateTrigger.Manual;
        var repository = Environment.GetEnvironmentVariable("BETTERGI_MAC_UPDATE_REPO");
        if (string.IsNullOrWhiteSpace(repository)
            || !int.TryParse(Environment.GetEnvironmentVariable("BETTERGI_MAC_UPDATE_CODE"), out var exitCode)
            || exitCode is <= 0 or >= 126)
        {
            if (manual) await ThemedMessageBox.InformationAsync(BetterGenshinImpact.Service.I18n.I18nService.Instance.Translate("请使用 BetterGI for YAAGL 安装包更新。"));
            return;
        }

        int.TryParse(Environment.GetEnvironmentVariable("BETTERGI_MAC_BUILD"), out var currentBuild);

        (int Build, string Url, string Title)? latest;
        try
        {
            latest = await FindLatestAsync(httpClientFactory, repository);
        }
        catch (Exception e)
        {
            logger.LogWarning("获取 BetterGI for YAAGL 最新版本信息失败：{Message}", e.Message);
            if (manual) await ThemedMessageBox.WarningAsync($"获取最新版本信息失败：{e.Message}");
            return;
        }

        if (latest is not { } release || release.Build <= currentBuild)
        {
            if (manual) await ThemedMessageBox.InformationAsync("当前已是最新版本！");
            return;
        }

        // 自动检查时，若正在执行任务或由命令行启动任务，不弹出会抢走游戏焦点的更新提示。
        // macOS 上弹窗会成为前台窗口，任务会因“当前获取焦点的窗口不是原神”而失败。
        if (!manual && (CommandLineOptions.Instance.HasTaskArgs || TaskControl.TaskSemaphore.CurrentCount == 0))
        {
            logger.LogInformation("发现新版本：{Title}。正在执行任务，暂不弹出更新提示，可稍后在设置中检查更新", release.Title);
            return;
        }

        var skipPath = Global.Absolute(SkipFile);
        if (!manual && File.Exists(skipPath) && File.ReadAllText(skipPath).Trim() == release.Build.ToString())
        {
            return;
        }

        var answer = await ThemedMessageBox.InformationAsync(
            $"发现新版本：{release.Title}\n更新期间 BetterGI 会关闭并自动重新打开，设置、配置组与脚本保持不变。\n现在更新吗？",
            "BetterGI for YAAGL 更新", MessageBoxButton.YesNo, MessageBoxResult.Yes);
        if (answer != MessageBoxResult.Yes)
        {
            if (!manual)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(skipPath)!);
                await File.WriteAllTextAsync(skipPath, release.Build.ToString());
            }

            return;
        }

        await File.WriteAllTextAsync(Global.Absolute(RequestFile), release.Url);
        App.GetService<IConfigService>()?.Flush();
        Environment.ExitCode = exitCode;
        Application.Current.Shutdown(exitCode);
    }

    /// <summary>返回带安装包的最新 YAAGL 构建。</summary>
    private static async Task<(int Build, string Url, string Title)?> FindLatestAsync(IHttpClientFactory httpClientFactory, string repository)
    {
        using var client = httpClientFactory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases?per_page=20");
        request.Headers.UserAgent.ParseAdd("BetterGI-YAAGL-Updater");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());

        (int Build, string Url, string Title)? best = null;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean()) continue;
            var tag = release.GetProperty("tag_name").GetString() ?? "";
            if (!tag.StartsWith(TagPrefix, StringComparison.Ordinal) || !int.TryParse(tag[TagPrefix.Length..], out var build)) continue;
            var url = release.GetProperty("assets").EnumerateArray()
                .Where(asset => asset.GetProperty("name").GetString() == AssetName)
                .Select(asset => asset.GetProperty("browser_download_url").GetString())
                .FirstOrDefault();
            if (url == null || best is { } current && current.Build >= build) continue;
            best = (build, url, release.GetProperty("name").GetString() is { Length: > 0 } name ? name : tag);
        }

        return best;
    }
}
