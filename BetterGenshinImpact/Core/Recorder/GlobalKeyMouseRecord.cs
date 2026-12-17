using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Monitor;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.Platform.Wine;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.View.Windows;
using Gma.System.MouseKeyHook;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Forms;
using Wpf.Ui.Violeta.Controls;

namespace BetterGenshinImpact.Core.Recorder;

public class GlobalKeyMouseRecord : Singleton<GlobalKeyMouseRecord>
{
    /// <summary>
    /// 配置根。单例没有创建方可以传参，暂时读配置根（见 task-context-removal.md 第 5 节）
    /// </summary>
    private static AllConfig Config => ConfigService.Config!;

    private readonly ILogger<GlobalKeyMouseRecord> _logger = App.GetLogger<GlobalKeyMouseRecord>();

    private KeyMouseRecorder? _recorder;

    /// <summary>
    /// 本次录制开始时传入的运行环境；录制期间的截图（主界面判断、视角记录）都使用它，未录制时为 null
    /// </summary>
    private volatile GameRuntime? _runtime;

    private readonly Dictionary<Keys, bool> _keyDownState = [];

    private IDisposable? _relativeMouseSubscription;

    private readonly System.Timers.Timer _timer = new();

    /// <summary>
    /// [Wine专用] 录制期间对轮询输入源的订阅，未录制或不在 Wine 下时为 null
    /// </summary>
    private IDisposable? _winePolledInput;

    /// <summary>
    /// [Wine专用] 滚轮无法录制的提示只输出一次
    /// </summary>
    private static bool _wineWheelWarned;

    private bool _isInMainUi = false; // 是否在主界面

    public KeyMouseRecorderStatus Status { get; set; } = KeyMouseRecorderStatus.Stop;

    public GlobalKeyMouseRecord()
    {
        _timer.Elapsed += Tick;
        _timer.Interval = 50; // ms
    }

    /// <summary>
    /// 开始键鼠录制。是否已经启动截图器由调用方检查（拿到 runtime 即表示已绑定）
    /// </summary>
    /// <param name="runtime">录制所作用的运行环境，录制期间一直使用它</param>
    /// <param name="inputType">相对鼠标移动的捕获方式</param>
    /// <returns>是否成功启动录制</returns>
    public async Task<bool> StartRecord(GameRuntime runtime,
        RelativeMouseInputType inputType = RelativeMouseInputType.DirectInput)
    {
        if (Status != KeyMouseRecorderStatus.Stop)
        {
            Toast.Warning("已经在录制状态，请不要重复启动录制功能");
            return false;
        }

        Status = KeyMouseRecorderStatus.Start;
        var taskTriggerStopped = false;
        try
        {
            runtime.Window.Activate();

            _logger.LogInformation("录制：{Text}", "实时任务已暂停");
            _logger.LogInformation("注意：录制时遇到主界面（鼠标永远在界面中心）和其他界面（鼠标可自由移动，比如地图等）的切换，请把手离开鼠标等待录制模式切换日志");

            for (var i = 3; i >= 1; i--)
            {
                _logger.LogInformation("{Sec}秒后启动录制...", i);
                await Task.Delay(1000);
            }

            TaskTriggerDispatcher.Instance().StopTimer();
            taskTriggerStopped = true;

            // 录制器与主界面判断都绑定到开始录制时的运行环境
            _runtime = runtime;
            _recorder = new KeyMouseRecorder(runtime, Config);
            var monitorFactory = App.GetService<IRelativeMouseInputMonitorFactory>()
                                 ?? throw new InvalidOperationException("相对鼠标捕获工厂未注册");
            _relativeMouseSubscription = monitorFactory
                .Get(inputType)
                .Subscribe(RelativeMouseMoved);

            // Wine 下没有全局钩子，改由轮询输入源提供按键、鼠标按键和光标移动
            StartWinePolledInput();

            _timer.Start();
            Status = KeyMouseRecorderStatus.Recording;

            _logger.LogInformation("录制：已启动，相对鼠标捕获方式：{InputType}", inputType);
            return true;
        }
        catch (Exception ex)
        {
            _timer.Stop();
            StopWinePolledInput();
            try
            {
                _relativeMouseSubscription?.Dispose();
            }
            catch (Exception disposeException)
            {
                _logger.LogWarning(disposeException, "清理相对鼠标捕获订阅失败");
            }
            _relativeMouseSubscription = null;
            _recorder = null;
            _runtime = null;

            if (taskTriggerStopped)
            {
                TaskTriggerDispatcher.Instance().StartTimer();
            }

            Status = KeyMouseRecorderStatus.Stop;
            _logger.LogError(ex, "启动键鼠录制失败，相对鼠标捕获方式：{InputType}", inputType);
            await ThemedMessageBox.ErrorAsync(
                $"启动键鼠录制失败：{ex.Message}",
                "键鼠录制启动失败");
            return false;
        }
    }

    public string StopRecord()
    {
        if (Status != KeyMouseRecorderStatus.Recording)
        {
            throw new InvalidOperationException("未处于录制中状态，无法停止");
        }

        _timer.Stop();
        StopWinePolledInput();

        var recorder = _recorder;
        _recorder = null;
        _runtime = null;
        var relativeMouseSubscription = _relativeMouseSubscription;
        _relativeMouseSubscription = null;

        try
        {
            relativeMouseSubscription?.Dispose();
            return recorder?.ToJsonMacro() ?? string.Empty;
        }
        finally
        {
            _logger.LogInformation("录制：{Text}", "结束录制");
            TaskTriggerDispatcher.Instance().StartTimer();
            Status = KeyMouseRecorderStatus.Stop;
        }
    }

    public void Tick(object? sender, EventArgs e)
    {
        // 只在录制期间、且录制开始时的运行环境仍然有效时截图判断主界面
        if (_runtime is not { IsStopping: false } runtime)
        {
            return;
        }

        var ra = runtime.CaptureToRectArea();
        var iconRa = ra.Find(ElementRecognition.Get("FriendChat", ra));
        var exist = iconRa.IsExist();
        if (exist != _isInMainUi)
        {
            _logger.LogInformation("录制：{Text}", exist ? "进入主界面，捕获鼠标相对移动" : "离开主界面，捕获鼠标绝对移动");
        }
        _isInMainUi = exist;
        iconRa.Dispose();
        ra.Dispose();
    }

    public void GlobalHookKeyDown(KeyEventArgs e, DateTime time)
    {
        // 排除热键
        if (e.KeyCode.ToString() == Config.HotKeyConfig.KeyMouseMacroRecordHotkey)
        {
            return;
        }

        if (_keyDownState.TryGetValue(e.KeyCode, out var v))
        {
            if (v)
            {
                return; // 处于按下状态的不再记录
            }
            else
            {
                _keyDownState[e.KeyCode] = true;
            }
        }
        else
        {
            _keyDownState.Add(e.KeyCode, true);
        }
        // Debug.WriteLine($"KeyDown: {e.KeyCode}");
        _recorder?.KeyDown(e, time);
    }

    public void GlobalHookKeyUp(KeyEventArgs e, DateTime time)
    {
        if (e.KeyCode.ToString() == Config.HotKeyConfig.Test1Hotkey)
        {
            return;
        }

        if (_keyDownState.TryGetValue(e.KeyCode, out bool state) && state)
        {
            // Debug.WriteLine($"KeyUp: {e.KeyCode}");
            _keyDownState[e.KeyCode] = false;
            _recorder?.KeyUp(e, time);
        }
    }

    public void GlobalHookMouseDown(MouseEventExtArgs e, DateTime time) => GlobalHookMouseDown(e.Button, e.X, e.Y, time);

    public void GlobalHookMouseDown(MouseButtons button, int x, int y, DateTime time)
    {
        // Debug.WriteLine($"MouseDown: {button}");
        _recorder?.MouseDown(button, x, y, time);
    }

    public void GlobalHookMouseUp(MouseEventExtArgs e, DateTime time) => GlobalHookMouseUp(e.Button, e.X, e.Y, time);

    public void GlobalHookMouseUp(MouseButtons button, int x, int y, DateTime time)
    {
        // Debug.WriteLine($"MouseUp: {button}");
        _recorder?.MouseUp(button, x, y, time);
    }

    public void GlobalHookMouseMoveTo(MouseEventExtArgs e, DateTime time) => GlobalHookMouseMoveTo(e.X, e.Y, time);

    public void GlobalHookMouseMoveTo(int x, int y, DateTime time)
    {
        if (_isInMainUi)
        {
            return;
        }
        // Debug.WriteLine($"MouseMove: {x}, {y}");
        _recorder?.MouseMoveTo(x, y, time);
    }
    
    public void GlobalHookMouseWheel(MouseEventExtArgs e, DateTime time)
    {
        // Debug.WriteLine($"MouseWheel: {e.Delta}");
        _recorder?.MouseWheel(e, time);
    }

    /// <summary>
    /// [Wine专用] Wine 下没有全局低级钩子，录制期间订阅界面线程上的轮询输入源，
    /// 按 MouseKeyMonitor 全局钩子回调的方式喂给录制器（同样经过 GlobalHookKeyDown 等方法，录制热键照常被排除）。
    /// 滚轮无法轮询，Wine 下不会录到滚轮事件
    /// </summary>
    private void StartWinePolledInput()
    {
        if (!WinePlatformAddon.IsRunningOnWine || _winePolledInput != null)
        {
            return;
        }

        // Wine 下录制结束后收不到松开事件，开始录制时清掉上次残留的按下状态
        _keyDownState.Clear();

        if (!_wineWheelWarned)
        {
            _wineWheelWarned = true;
            _logger.LogWarning("录制：当前运行在 Wine 下，键鼠改为轮询捕获，鼠标滚轮无法录制");
        }

        _winePolledInput = WinePolledInput.Subscribe(new WinePolledInputHandlers
        {
            KeyDown = (keyData, time) =>
            {
                if (Status == KeyMouseRecorderStatus.Recording) GlobalHookKeyDown(new KeyEventArgs(keyData), time);
            },
            KeyUp = (keyData, time) =>
            {
                if (Status == KeyMouseRecorderStatus.Recording) GlobalHookKeyUp(new KeyEventArgs(keyData), time);
            },
            MouseDown = (button, x, y, time) =>
            {
                if (Status == KeyMouseRecorderStatus.Recording) GlobalHookMouseDown(button, x, y, time);
            },
            MouseUp = (button, x, y, time) =>
            {
                if (Status == KeyMouseRecorderStatus.Recording) GlobalHookMouseUp(button, x, y, time);
            },
            MouseMove = (x, y, time) =>
            {
                if (Status == KeyMouseRecorderStatus.Recording) GlobalHookMouseMoveTo(x, y, time);
            },
        });
    }

    private void StopWinePolledInput()
    {
        var subscription = _winePolledInput;
        _winePolledInput = null;
        subscription?.Dispose();
    }

    private void RelativeMouseMoved(object? sender, RelativeMouseMoveEventArgs e)
    {
        if (e is { DeltaX: 0, DeltaY: 0 } || !_isInMainUi)
        {
            return;
        }
        // Debug.WriteLine($"MouseMoveBy: {e.DeltaX}, {e.DeltaY}");
        _recorder?.MouseMoveBy(e);
    }
}

public enum KeyMouseRecorderStatus
{
    Start,
    Recording,
    Stop
}
