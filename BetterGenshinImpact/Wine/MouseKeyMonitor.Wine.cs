using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using System.Windows.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Model;
using BetterGenshinImpact.Platform.Wine;

namespace BetterGenshinImpact.Core.Monitor
{
    public partial class MouseKeyMonitor
    {
        private WinePlatformAddon? _wineAddon;

        /// <summary>
        /// [Wine专用] 尝试初始化轮询机制
        /// </summary>
        private void TrySubscribeWinePolling()
        {
            // 如果不是 Wine，直接返回，确保安全
            if (!WinePlatformAddon.IsRunningOnWine)
                return;

            // 初始化 Addon 工具
            _wineAddon = new WinePlatformAddon(null);

            // 启动轮询，指向下方的 PollingLoop
            _wineAddon.StartPolling(PollingLoop, 15);

            // 快捷键：Wine 下没有全局钩子，"键鼠监听"类型的快捷键和鼠标侧键靠界面线程上的轮询触发
            StartShortcutPolling();
        }

        /// <summary>
        /// [Wine专用] 轮询循环逻辑
        /// </summary>
        private void PollingLoop()
        {
            // 1. 处理 F 键 (交互键)
            bool isFDown = WinePlatformAddon.IsKeyDown(_pickUpKey);
            if (isFDown)
            {
                if (_firstFKeyDownTime == DateTime.MaxValue)
                {
                    _firstFKeyDownTime = DateTime.Now; // 刚按下
                }
                else
                {
                    // 按住中：检查是否达到连发阈值
                    var timeSpan = DateTime.Now - _firstFKeyDownTime;
                    if (
                        timeSpan.TotalMilliseconds > 200
                        && Config.MacroConfig.FPressHoldToContinuationEnabled
                        && !_fTimer.Enabled
                    )
                    {
                        _fTimer.Start();
                    }
                }
            }
            else
            {
                // 松开
                if (_firstFKeyDownTime != DateTime.MaxValue)
                {
                    _firstFKeyDownTime = DateTime.MaxValue;
                    _fTimer.Stop();
                }
            }

            // 2. 处理 Space 键 (跳跃键)
            bool isSpaceDown = WinePlatformAddon.IsKeyDown(_releaseControlKey);
            if (isSpaceDown)
            {
                if (_firstSpaceKeyDownTime == DateTime.MaxValue)
                {
                    _firstSpaceKeyDownTime = DateTime.Now;
                }
                else
                {
                    var timeSpan = DateTime.Now - _firstSpaceKeyDownTime;
                    if (
                        timeSpan.TotalMilliseconds > 300
                        && Config.MacroConfig.SpacePressHoldToContinuationEnabled
                        && !_spaceTimer.Enabled
                    )
                    {
                        _spaceTimer.Start();
                    }
                }
            }
            else
            {
                if (_firstSpaceKeyDownTime != DateTime.MaxValue)
                {
                    _firstSpaceKeyDownTime = DateTime.MaxValue;
                    _spaceTimer.Stop();
                }
            }
        }

        private static readonly TimeSpan ShortcutPollInterval = TimeSpan.FromMilliseconds(15);
        // 与 Windows 默认键盘重复一致：按住约 0.5 秒后开始连发，约每 33 毫秒一次
        private static readonly TimeSpan ShortcutRepeatDelay = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan ShortcutRepeatInterval = TimeSpan.FromMilliseconds(33);

        // 以下状态只在界面线程上读写
        private DispatcherTimer? _shortcutTimer;
        private readonly Dictionary<Keys, DateTime> _heldShortcutKeys = [];
        private readonly HashSet<MouseButtons> _heldShortcutButtons = [];
        private readonly HashSet<Keys> _primedShortcutKeys = [];
        private bool _chatKeyHeld;
        private object? _chatKeySetting;
        private Keys _chatKey = Keys.None;

        private void StartShortcutPolling()
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            dispatcher?.InvokeAsync(() =>
            {
                if (_shortcutTimer != null || _disposed || !_isSubscribed)
                    return;
                _shortcutTimer = new DispatcherTimer(DispatcherPriority.Input, dispatcher) { Interval = ShortcutPollInterval };
                _shortcutTimer.Tick += (_, _) => PollShortcuts();
                _shortcutTimer.Start();
            });
        }

        private void StopShortcutPolling()
        {
            var timer = _shortcutTimer;
            var dispatcher = timer?.Dispatcher ?? System.Windows.Application.Current?.Dispatcher;
            dispatcher?.InvokeAsync(() =>
            {
                timer?.Stop();
                if (ReferenceEquals(_shortcutTimer, timer))
                    _shortcutTimer = null;
                _heldShortcutKeys.Clear();
                _heldShortcutButtons.Clear();
                _primedShortcutKeys.Clear();
                _chatKeyHeld = false;
            });
        }

        /// <summary>
        /// [Wine专用] 在界面线程上轮询已绑定的快捷键和鼠标侧键，按 Windows 全局钩子的方式分发：
        /// 按下时调用 HotKeyDown（按住时按系统节奏重复），松开时调用 HotKeyUp，并在分发时才查找快捷键，
        /// 与 GlobalHookKeyDown / GlobalHookMouseDownExt 的行为一致
        /// </summary>
        private void PollShortcuts()
        {
            try
            {
                var gameForeground = SystemControl.IsGameForeground(App.GetService<GameRuntimeService>()?.Current?.Window);

                // 聊天键：游戏在前台时按下聊天键会暂时屏蔽快捷键。按键名换算可能抛异常，只在设置变化时换算
                var chatSetting = (object)Config.KeyBindingsConfig.OpenChatScreen;
                if (!Equals(chatSetting, _chatKeySetting))
                {
                    _chatKeySetting = chatSetting;
                    _chatKey = Config.KeyBindingsConfig.OpenChatScreen.ToWinFormKeys();
                }
                var chatDown = _chatKey != Keys.None && WinePlatformAddon.IsKeyDown(_chatKey);
                if (chatDown && !_chatKeyHeld && gameForeground)
                    ChatUiHotkeyGuard.PrimeFromChatKey(_chatKey);
                _chatKeyHeld = chatDown;

                var now = DateTime.UtcNow;

                // 已解绑的按键直接忘掉，不补发松开事件（Windows 上解绑后同样收不到）
                foreach (var key in _heldShortcutKeys.Keys.Where(k => !KeyboardHook.AllKeyboardHooks.ContainsKey(k)).ToList())
                    _heldShortcutKeys.Remove(key);
                _primedShortcutKeys.IntersectWith(KeyboardHook.AllKeyboardHooks.Keys);

                foreach (var key in KeyboardHook.AllKeyboardHooks.Keys.ToList())
                {
                    if (key == Keys.None)
                        continue;
                    var state = WinePlatformAddon.GetAsyncKeyStateRaw(key);
                    // 新绑定的按键先读一次，丢掉绑定前留下的"按过"标记，避免误触发
                    if (_primedShortcutKeys.Add(key) && (state & 0x8000) == 0)
                        continue;
                    var down = (state & 0x8000) != 0;
                    if (down)
                    {
                        if (!_heldShortcutKeys.TryGetValue(key, out var nextRepeat))
                        {
                            _heldShortcutKeys[key] = now + ShortcutRepeatDelay;
                            HotKeyDown(this, new KeyEventArgs(key));
                        }
                        else if (now >= nextRepeat)
                        {
                            _heldShortcutKeys[key] = now + ShortcutRepeatInterval;
                            HotKeyDown(this, new KeyEventArgs(key));
                        }
                    }
                    else if (_heldShortcutKeys.Remove(key))
                    {
                        HotKeyUp(this, new KeyEventArgs(key));
                    }
                    else if ((state & 0x0001) != 0)
                    {
                        // 两次轮询之间按下又松开的短按
                        HotKeyDown(this, new KeyEventArgs(key));
                        HotKeyUp(this, new KeyEventArgs(key));
                    }
                }

                foreach (var button in _heldShortcutButtons.Where(b => !MouseHook.AllMouseHooks.ContainsKey(b)).ToList())
                    _heldShortcutButtons.Remove(button);

                foreach (var button in MouseHook.AllMouseHooks.Keys.ToList())
                {
                    var vk = button switch
                    {
                        MouseButtons.Right => Keys.RButton,
                        MouseButtons.Middle => Keys.MButton,
                        MouseButtons.XButton1 => Keys.XButton1,
                        MouseButtons.XButton2 => Keys.XButton2,
                        _ => Keys.None,
                    };
                    if (vk == Keys.None)
                        continue;
                    var state = WinePlatformAddon.GetAsyncKeyStateRaw(vk);
                    if (_primedShortcutKeys.Add(vk) && (state & 0x8000) == 0)
                        continue;
                    var down = (state & 0x8000) != 0;
                    if (down && _heldShortcutButtons.Add(button))
                    {
                        if (MouseHook.AllMouseHooks.TryGetValue(button, out var hook)) hook.ButtonDown(button);
                    }
                    else if (!down && _heldShortcutButtons.Remove(button))
                    {
                        if (MouseHook.AllMouseHooks.TryGetValue(button, out var hook)) hook.ButtonUp(button);
                    }
                    else if (!down && (state & 0x0001) != 0 && MouseHook.AllMouseHooks.TryGetValue(button, out var tapHook))
                    {
                        tapHook.ButtonDown(button);
                        tapHook.ButtonUp(button);
                    }
                }
            }
            catch (Exception e)
            {
                // 与 Windows 钩子一样，单次处理出错不能让后续快捷键失效
                Debug.WriteLine($"Wine 快捷键轮询出错：{e}");
            }
        }

        private void DisposeWineAddon()
        {
            StopShortcutPolling();
            _wineAddon?.Dispose();
            _wineAddon = null;
        }
    }
}
