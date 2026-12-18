using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.Core.Script.Dependence;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.Core.Script.Project;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notification.Model.Enum;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Service;

public partial class ScriptService : IScriptService
{
    private readonly ILogger<ScriptService> _logger = App.GetLogger<ScriptService>();
    private readonly TaskTriggerDispatcher _triggers;

    /// <summary>
    /// 连续因截图丢失而失败的脚本数达到该值时，结束本次运行
    /// </summary>
    private const int MaxConsecutiveCaptureLostFailures = 3;

    /// <summary>
    /// 截图丢失后等待游戏画面恢复的最长时间
    /// </summary>
    private static readonly TimeSpan CaptureRecoveryTimeout = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 等待游戏画面恢复时的检查间隔
    /// </summary>
    private static readonly TimeSpan CaptureRecoveryPollInterval = TimeSpan.FromSeconds(5);

    public ScriptService(TaskTriggerDispatcher triggers)
    {
        _triggers = triggers;
    }

    private static bool IsCurrentHourEqual(string input)
    {
        // 尝试将输入字符串转换为整数
        if (int.TryParse(input, out int hour))
        {
            // 验证小时是否在合法范围内（0-23）
            if (hour is >= 0 and <= 23)
            {
                // 获取当前小时数
                int currentHour = DateTime.Now.Hour;
                // 判断是否相等
                return currentHour == hour;
            }
        }

        // 如果输入非数字或不合法，返回 false
        return false;
    }
    public bool ShouldSkipTask(ScriptGroupProject project)
    {

        if (project.GroupInfo is { Config.PathingConfig.Enabled: true } )
        {
            if (IsCurrentHourEqual(project.GroupInfo.Config.PathingConfig.SkipDuring))
            {
                _logger.LogInformation($"{project.Name}任务已到禁止执行时段，将跳过！");
                return true;
            }

            var tcc = project.GroupInfo.Config.PathingConfig.TaskCycleConfig;
            if (tcc.Enable)
            {
                int index = tcc.GetExecutionOrder();
                if (index == -1)
                {
                    _logger.LogInformation($"{project.Name}周期配置参数错误，配置将不生效，任务正常执行！");
                }
                else if (index != tcc.Index)
                {
                    _logger.LogInformation($"{project.Name}任务已经不在执行周期（当前值${index}!=配置值${tcc.Index}），将跳过此任务！");
                    return true;
                }
               
            }
            
        }

        return false; // 不跳过
    }
    
    
    
    
    /// <summary>
    /// 使用调用方提供的取消令牌顺序执行配置组项目。
    /// </summary>
    /// <param name="projectList">需要执行的配置组项目。</param>
    /// <param name="groupName">配置组名称。</param>
    /// <param name="runtime">所属顶层任务使用的运行环境。</param>
    /// <param name="ct">所属顶层任务的取消令牌。</param>
    public async Task RunMulti(GameRuntime runtime, IEnumerable<ScriptGroupProject> projectList, string? groupName, CancellationToken ct)
    {
        groupName ??= "默认";
        ct.ThrowIfCancellationRequested();

        var list = ReloadScriptProjects(projectList);
        
        //恢复临时的跳过标志
        foreach (var scriptGroupProject in projectList)
        {
            scriptGroupProject.SkipFlag = false;
        }



        // // 针对JS 脚本，检查是否包含定时器操作
        // var jsProjects = ExtractJsProjects(list);
        // if (!hasTimer && jsProjects.Count > 0)
        // {
        //     var codeList = await ReadCodeList(jsProjects);
        //     hasTimer = HasTimerOperation(codeList);
        // }

        if (!string.IsNullOrEmpty(groupName))
        {
            // if (hasTimer)
            // {
            //     _logger.LogInformation("配置组 {Name} 包含实时任务操作调用", groupName);
            // }

            _logger.LogInformation("配置组 {Name} 加载完成，共{Cnt}个脚本，开始执行", groupName, list.Count);
        }

        // var timerOperation = hasTimer ? DispatcherTimerOperationEnum.UseCacheImageWithTriggerEmpty : DispatcherTimerOperationEnum.UseSelfCaptureImage;

        
        bool fisrt = true;
        var stopwatch = new Stopwatch();
        // 连续因截图丢失而失败的脚本数，任意脚本未因截图丢失而失败时清零
        var consecutiveCaptureLost = 0;
        // 月卡检测绑定本轮运行环境
        var blessingOfTheWelkinMoonTask = new BlessingOfTheWelkinMoonTask(runtime);

        // 按配置组顺序执行任务，仍检查临时跳过标志、禁用状态、时段与周期规则。
        foreach (var project in list)
        {
            if (project is { SkipFlag: true } || ShouldSkipTask(project))
            {
                continue;
            }

            //月卡检测
            await blessingOfTheWelkinMoonTask.Start(ct);
            if (project.Status != "Enabled")
            {
                _logger.LogInformation("脚本 {Name} 状态为禁用，跳过执行", project.Name);
                continue;
            }

            ct.ThrowIfCancellationRequested();

            if (fisrt)
            {
                fisrt = false;
                Notify.Event(NotificationEvent.GroupStart).Success($"配置组{groupName}启动");
            }

            // 画面丢失导致失败的脚本在画面恢复后重新执行一次，避免短暂断开就漏掉这条路线
            var retriedAfterCaptureLost = false;
            for (var i = 0; i < project.RunNum; i++)
            {
                var captureLost = false;
                try
                {
                    _triggers.ClearTriggers();
                    _logger.LogInformation("------------------------------");
                    stopwatch.Reset();
                    stopwatch.Start();

                    await ExecuteProject(runtime, project, ct);
                    consecutiveCaptureLost = 0;

                    //多次执行时及时中断
                    if (project.RunNum > 1 && ShouldSkipTask(project))
                    {
                        continue;
                    }
                }
                catch (NormalEndException)
                {
                    throw;
                }
                catch (OperationCanceledException e)
                {
                    _logger.LogInformation("取消执行配置组: {Msg}", e.Message);
                    throw;
                }
                catch (Exception e)
                {
                    _logger.LogDebug(e, "执行脚本时发生异常");
                    _logger.LogError("执行脚本时发生异常: {Msg}", e.Message);
                    captureLost = CaptureLostException.IsInChain(e);
                    if (!captureLost)
                    {
                        consecutiveCaptureLost = 0;
                    }
                }
                finally
                {
                    stopwatch.Stop();
                    var elapsedTime = TimeSpan.FromMilliseconds(stopwatch.ElapsedMilliseconds);
                    // _logger.LogDebug("→ 脚本执行结束: {Name}, 耗时: {ElapsedMilliseconds} 毫秒", project.Name, stopwatch.ElapsedMilliseconds);
                    _logger.LogInformation("→ 脚本执行结束: {Name}, 耗时: {Minutes}分{Seconds:0.000}秒", project.Name,
                        elapsedTime.Hours * 60 + elapsedTime.Minutes, elapsedTime.TotalSeconds % 60);
                    _logger.LogInformation("------------------------------");
                }

                if (captureLost)
                {
                    consecutiveCaptureLost++;
                    await HandleCaptureLostAsync(runtime, consecutiveCaptureLost, groupName, ct);
                    // 恢复画面可能等了几分钟，重新执行前仍按时段与周期规则判断
                    if (!retriedAfterCaptureLost && !ShouldSkipTask(project))
                    {
                        retriedAfterCaptureLost = true;
                        _logger.LogInformation("重新执行因画面丢失而中断的脚本: {Name}", project.Name);
                        i--;
                    }
                }

                await Task.Delay(1000, ct);
            }
        }

        // 还原定时器
        // TaskTriggerDispatcher.Instance().SetTriggers(GameTaskManager.LoadInitialTriggers());

        if (!string.IsNullOrEmpty(groupName))
        {
            _logger.LogInformation("配置组 {Name} 执行结束", groupName);
        }

        if (!fisrt && !ct.IsCancellationRequested)
        {
            Notify.Event(NotificationEvent.GroupEnd).Success($"配置组{groupName}结束");
        }
    }

    /// <summary>
    /// 脚本因截图丢失而失败后的处理：未达到连续失败上限时等待游戏画面恢复后继续；
    /// 达到上限或等待超时则记录错误、发送通知，并抛出 <see cref="CaptureLostException"/> 结束本次运行，避免后续脚本空转
    /// </summary>
    /// <exception cref="CaptureLostException">游戏画面持续无法截取</exception>
    private async Task HandleCaptureLostAsync(GameRuntime runtime, int consecutiveCaptureLost, string groupName, CancellationToken ct)
    {
        string reason;
        if (consecutiveCaptureLost < MaxConsecutiveCaptureLostFailures)
        {
            _logger.LogWarning("无法截取游戏画面，暂停执行后续脚本，等待游戏画面恢复（每 {Interval} 秒检查一次，最长等待 {Timeout} 分钟）",
                (int)CaptureRecoveryPollInterval.TotalSeconds, (int)CaptureRecoveryTimeout.TotalMinutes);
            if (await WaitForCaptureAsync(runtime, ct))
            {
                _logger.LogInformation("游戏画面已恢复，继续执行");
                return;
            }

            reason = $"等待 {(int)CaptureRecoveryTimeout.TotalMinutes} 分钟后仍无法截取游戏画面";
        }
        else
        {
            reason = $"连续 {consecutiveCaptureLost} 次执行脚本时无法截取游戏画面";
        }

        _logger.LogError("{Reason}，配置组 {Name} 停止执行。请检查显示器是否已关闭或断开、游戏窗口是否被最小化或遮挡", reason, groupName);
        Notify.Event(NotificationEvent.GroupEnd).Error($"配置组{groupName}已停止：{reason}（显示器关闭或断开、游戏被最小化等）");
        throw new CaptureLostException();
    }

    /// <summary>
    /// 每隔一段时间尝试截取一帧，直到成功或超时
    /// </summary>
    /// <returns>游戏画面是否已恢复</returns>
    private async Task<bool> WaitForCaptureAsync(GameRuntime runtime, CancellationToken ct)
    {
        var waitStopwatch = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (runtime.IsStopping)
            {
                throw new NormalEndException("游戏运行环境已停止");
            }

            if (ProbeCapture(runtime))
            {
                return true;
            }

            if (waitStopwatch.Elapsed >= CaptureRecoveryTimeout)
            {
                return false;
            }

            await Task.Delay(CaptureRecoveryPollInterval, ct);
        }
    }

    /// <summary>
    /// 尝试截取一帧并立即释放，不重试
    /// </summary>
    private bool ProbeCapture(GameRuntime runtime)
    {
        try
        {
            using var frame = runtime.Capture.Capture();
            return frame != null && !frame.Frame.Empty();
        }
        catch (Exception e)
        {
            // 截图连接中断（IOException、SocketException）或截图器随运行环境停止而被释放时视为本次没有帧，
            // 运行环境停止交给外层的停止检查处理
            _logger.LogDebug(e, "等待游戏画面恢复时截图失败");
            return false;
        }
    }

    private List<ScriptGroupProject> ReloadScriptProjects(IEnumerable<ScriptGroupProject> projectList)
    {
        var list = new List<ScriptGroupProject>();
        foreach (var project in projectList)
        {
            if (project.Type == "Javascript")
            {
                var newProject = new ScriptGroupProject(new ScriptProject(project.FolderName));
                CopyProjectProperties(project, newProject);
                list.Add(newProject);
            }
            else if (project.Type == "KeyMouse")
            {
                var newProject = ScriptGroupProject.BuildKeyMouseProject(project.Name);
                CopyProjectProperties(project, newProject);
                list.Add(newProject);
            }
            else if (project.Type == "Pathing")
            {
                var newProject = ScriptGroupProject.BuildPathingProject(project.Name, project.FolderName);
                CopyProjectProperties(project, newProject);
                list.Add(newProject);
                // hasTimer = true;
            }
            else if (project.Type == "Shell")
            {
                var newProject = ScriptGroupProject.BuildShellProject(project.Name);
                CopyProjectProperties(project, newProject);
                list.Add(newProject);
                // hasTimer = true;
            }
        }

        return list;
    }

    private void CopyProjectProperties(ScriptGroupProject source, ScriptGroupProject target)
    {
        target.Status = source.Status;
        target.Schedule = source.Schedule;
        target.RunNum = source.RunNum;
        target.JsScriptSettingsObject = source.JsScriptSettingsObject;
        target.GroupInfo = source.GroupInfo;
        target.AllowJsNotification = source.AllowJsNotification;
        target.AllowJsHTTPHash = source.AllowJsHTTPHash;
        target.SkipFlag = source.SkipFlag;
    }

    // private List<ScriptProject> ExtractJsProjects(List<ScriptGroupProject> list)
    // {
    //     var jsProjects = new List<ScriptProject>();
    //     foreach (var project in list)
    //     {
    //         if (project is { Type: "Javascript", Project: not null })
    //         {
    //             jsProjects.Add(project.Project);
    //         }
    //     }
    //
    //     return jsProjects;
    // }

    /// <summary>
    /// 使用配置组所属顶层任务的令牌执行一个项目。
    /// </summary>
    private async Task ExecuteProject(GameRuntime runtime, ScriptGroupProject project, CancellationToken ct)
    {
        RunnerContext.Instance.CurrentScriptProject = project;
        if (project.Type == "Javascript")
        {
            if (project.Project == null)
            {
                throw new Exception("Project 为空");
            }

            _logger.LogInformation("→ 开始执行JS脚本: {Name}", project.Name);
            var hasSettingsBeforeRun = project.JsScriptSettingsObject != null;
            try
            {
                await project.Run(runtime, ct);
            }
            finally
            {
                SaveScriptGroupAfterJsRun(project, hasSettingsBeforeRun);
            }
        }
        else if (project.Type == "KeyMouse")
        {
            _logger.LogInformation("→ 开始执行键鼠脚本: {Name}", project.Name);
            await project.Run(runtime, ct);
        }
        else if (project.Type == "Pathing")
        {
            _logger.LogInformation("→ 开始执行地图追踪任务: {Name}", project.Name);
            await project.Run(runtime, ct);
        }
        else if (project.Type == "Shell")
        {
            _logger.LogInformation("→ 开始执行shell: {Name}", project.Name);
            await project.Run(runtime, ct);
        }
    }

    private void SaveScriptGroupAfterJsRun(ScriptGroupProject project, bool hasSettingsBeforeRun)
    {
        if (!hasSettingsBeforeRun)
        {
            project.JsScriptSettingsObject = null;
            return;
        }

        var scriptGroup = project.GroupInfo!;
        try
        {
            var scriptGroupPath = Global.Absolute(@"User\ScriptGroup");
            if (!Directory.Exists(scriptGroupPath))
            {
                Directory.CreateDirectory(scriptGroupPath);
            }

            var file = Path.Combine(scriptGroupPath, $"{scriptGroup.Name}.json");
            scriptGroup.WriteToFileAtomically(file);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "保存JS脚本配置组失败: {GroupName}", scriptGroup.Name);
        }
    }

    private async Task<List<string>> ReadCodeList(List<ScriptProject> list)
    {
        var codeList = new List<string>();
        foreach (var project in list)
        {
            var code = await project.LoadCode();
            codeList.Add(code);
        }

        return codeList;
    }

    private bool HasTimerOperation(IEnumerable<string> codeList)
    {
        return codeList.Any(code => DispatcherAddTimerRegex().IsMatch(code));
    }

    [GeneratedRegex(@"^(?!\s*\/\/)\s*dispatcher\.\s*addTimer", RegexOptions.Multiline)]
    private static partial Regex DispatcherAddTimerRegex();
}
