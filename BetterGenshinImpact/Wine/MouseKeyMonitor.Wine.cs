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

    /// <summary>
    /// [Wine专用] 轮询输入源的事件回调。时间为 DateTime.UtcNow，坐标为 GetCursorPos 得到的屏幕坐标
    /// </summary>
    public sealed class WinePolledInputHandlers
    {
        /// <summary>按键按下，参数为带 Control/Shift/Alt 修饰位的 KeyData，与 Gma 全局钩子给出的一致</summary>
        public Action<Keys, DateTime>? KeyDown { get; init; }

        /// <summary>按键松开，参数同 KeyDown</summary>
        public Action<Keys, DateTime>? KeyUp { get; init; }

        /// <summary>鼠标按键按下：按键、屏幕 X、屏幕 Y、时间</summary>
        public Action<MouseButtons, int, int, DateTime>? MouseDown { get; init; }

        /// <summary>鼠标按键松开：按键、屏幕 X、屏幕 Y、时间</summary>
        public Action<MouseButtons, int, int, DateTime>? MouseUp { get; init; }

        /// <summary>光标移动：屏幕 X、屏幕 Y、时间</summary>
        public Action<int, int, DateTime>? MouseMove { get; init; }
    }

    /// <summary>
    /// [Wine专用] 轮询式键鼠输入源。
    /// Wine 下没有可用的全局低级钩子（BetterGI 在 Wine 下从不订阅 Gma 的 GlobalHook），
    /// 这里在界面线程上用 DispatcherTimer 轮询 GetAsyncKeyState / GetCursorPos，
    /// 产生虚拟键 0x08..0xFE（不含鼠标键，也不含不分左右的 Shift/Ctrl/Alt，Windows 钩子同样只报左右键）和鼠标按键的按下/松开边沿，以及光标移动事件。
    /// 只在有订阅者时运行（正在录制键鼠宏，或至少有一个未释放的 JS KeyMouseHook）。
    /// 限制：
    /// 1. 鼠标滚轮没有可轮询的状态，无法捕获；
    /// 2. 只产生边沿，不模拟按住时的系统自动重复按下；
    /// 3. 两次轮询之间按下又松开的短按靠 0x0001 位补发，该位被进程内所有 GetAsyncKeyState 调用方（包括快捷键轮询）共享，极短的按键可能只被其中一方看到。
    /// </summary>
    public static class WinePolledInput
    {
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

        private const int FirstVk = 0x08;
        private const int LastVk = 0xFE;

        private const int VkLShift = 0xA0, VkRShift = 0xA1, VkLControl = 0xA2, VkRControl = 0xA3, VkLMenu = 0xA4, VkRMenu = 0xA5;

        private static readonly (Keys Vk, MouseButtons Button)[] MouseVks =
        [
            (Keys.LButton, MouseButtons.Left),
            (Keys.RButton, MouseButtons.Right),
            (Keys.MButton, MouseButtons.Middle),
            (Keys.XButton1, MouseButtons.XButton1),
            (Keys.XButton2, MouseButtons.XButton2),
        ];

        private static readonly object Gate = new();
        private static readonly List<WinePolledInputHandlers> Subscribers = [];
        private static WinePolledInputHandlers[] _snapshot = [];

        // 以下状态只在界面线程上读写
        private static DispatcherTimer? _timer;
        private static bool _primed;
        private static readonly short[] KeyStates = new short[256];
        private static readonly bool[] DownNow = new bool[256];
        private static readonly bool[] HeldKeys = new bool[256];
        private static readonly bool[] HeldBefore = new bool[256];
        private static readonly bool[] HeldButtons = new bool[5];
        private static bool _hasCursor;
        private static int _lastX;
        private static int _lastY;

        /// <summary>
        /// 订阅轮询输入。可在任意线程调用，回调在界面线程上触发；释放返回值即退订，没有订阅者时轮询停止
        /// </summary>
        public static IDisposable Subscribe(WinePolledInputHandlers handlers)
        {
            ArgumentNullException.ThrowIfNull(handlers);
            lock (Gate)
            {
                Subscribers.Add(handlers);
                _snapshot = Subscribers.ToArray();
            }
            RequestUpdate();
            return new Subscription(handlers);
        }

        private static void Unsubscribe(WinePolledInputHandlers handlers)
        {
            lock (Gate)
            {
                if (!Subscribers.Remove(handlers))
                    return;
                _snapshot = Subscribers.ToArray();
            }
            RequestUpdate();
        }

        private static void RequestUpdate()
        {
            System.Windows.Application.Current?.Dispatcher?.InvokeAsync(UpdateTimer);
        }

        /// <summary>
        /// 按订阅者数量启停定时器，只在界面线程上调用
        /// </summary>
        private static void UpdateTimer()
        {
            bool needed;
            lock (Gate)
                needed = Subscribers.Count > 0;

            if (needed && _timer == null)
            {
                _primed = false;
                _timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = PollInterval };
                _timer.Tick += (_, _) => Poll();
                _timer.Start();
                // 立即读一次作为基准，丢掉启动前留下的"按过"标记
                Poll();
            }
            else if (!needed && _timer != null)
            {
                _timer.Stop();
                _timer = null;
                _primed = false;
            }
        }

        private static void Poll()
        {
            WinePolledInputHandlers[] subscribers;
            lock (Gate)
                subscribers = _snapshot;
            if (subscribers.Length == 0)
            {
                // 状态不再更新，下次有订阅者时重新取基准
                _primed = false;
                return;
            }

            try
            {
                var now = DateTime.UtcNow;
                var priming = !_primed;
                _primed = true;

                // 1. 光标位置
                if (Vanara.PInvoke.User32.GetCursorPos(out var cursor))
                {
                    var moved = _hasCursor && (cursor.X != _lastX || cursor.Y != _lastY);
                    _hasCursor = true;
                    _lastX = cursor.X;
                    _lastY = cursor.Y;
                    if (moved && !priming)
                    {
                        int x = _lastX, y = _lastY;
                        foreach (var h in subscribers)
                            if (h.MouseMove is { } move) Invoke(() => move(x, y, now));
                    }
                }

                // 2. 鼠标按键
                for (var i = 0; i < MouseVks.Length; i++)
                {
                    var (vk, button) = MouseVks[i];
                    var state = WinePlatformAddon.GetAsyncKeyStateRaw(vk);
                    var down = (state & 0x8000) != 0;
                    if (priming)
                    {
                        HeldButtons[i] = down;
                        continue;
                    }
                    int x = _lastX, y = _lastY;
                    if (down != HeldButtons[i])
                    {
                        HeldButtons[i] = down;
                        foreach (var h in subscribers)
                        {
                            if ((down ? h.MouseDown : h.MouseUp) is { } handler) Invoke(() => handler(button, x, y, now));
                        }
                    }
                    else if (!down && (state & 0x0001) != 0)
                    {
                        // 两次轮询之间按下又松开的短按
                        foreach (var h in subscribers)
                        {
                            if (h.MouseDown is { } mouseDown) Invoke(() => mouseDown(button, x, y, now));
                            if (h.MouseUp is { } mouseUp) Invoke(() => mouseUp(button, x, y, now));
                        }
                    }
                }

                // 3. 键盘：先读完全部状态，再按读到的状态换算修饰位并分发
                for (var vk = FirstVk; vk <= LastVk; vk++)
                {
                    if (IsSkippedVk(vk))
                        continue;
                    KeyStates[vk] = WinePlatformAddon.GetAsyncKeyStateRaw((Keys)vk);
                    DownNow[vk] = (KeyStates[vk] & 0x8000) != 0;
                }
                Array.Copy(HeldKeys, HeldBefore, HeldKeys.Length);

                for (var vk = FirstVk; vk <= LastVk; vk++)
                {
                    if (IsSkippedVk(vk))
                        continue;
                    var down = DownNow[vk];
                    if (priming)
                    {
                        HeldKeys[vk] = down;
                        continue;
                    }
                    if (down != HeldKeys[vk])
                    {
                        HeldKeys[vk] = down;
                        var keyData = (Keys)vk | ModifiersFor(vk);
                        foreach (var h in subscribers)
                        {
                            if ((down ? h.KeyDown : h.KeyUp) is { } handler) Invoke(() => handler(keyData, now));
                        }
                    }
                    else if (!down && (KeyStates[vk] & 0x0001) != 0)
                    {
                        var keyData = (Keys)vk | ModifiersFor(vk);
                        foreach (var h in subscribers)
                        {
                            if (h.KeyDown is { } keyDown) Invoke(() => keyDown(keyData, now));
                            if (h.KeyUp is { } keyUp) Invoke(() => keyUp(keyData, now));
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Debug.WriteLine($"Wine 键鼠轮询出错：{e}");
            }
        }

        /// <summary>
        /// 不轮询的虚拟键：不分左右的 Shift/Ctrl/Alt（Windows 低级钩子只报 LShiftKey 等左右键，避免重复事件）
        /// </summary>
        private static bool IsSkippedVk(int vk) => vk is 0x10 or 0x11 or 0x12;

        /// <summary>
        /// 换算 KeyData 的修饰位。与 Gma 一致：修饰键自身按下时不带自身修饰位，松开时带（钩子回调时系统键状态尚未更新）
        /// </summary>
        private static Keys ModifiersFor(int vk)
        {
            var mods = Keys.None;
            if (GroupDown(vk, VkLControl, VkRControl)) mods |= Keys.Control;
            if (GroupDown(vk, VkLShift, VkRShift)) mods |= Keys.Shift;
            if (GroupDown(vk, VkLMenu, VkRMenu)) mods |= Keys.Alt;
            return mods;
        }

        private static bool GroupDown(int vk, int left, int right)
        {
            var source = vk == left || vk == right ? HeldBefore : DownNow;
            return source[left] || source[right];
        }

        /// <summary>
        /// 单个订阅者出错不能影响其他订阅者和后续轮询
        /// </summary>
        private static void Invoke(Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Debug.WriteLine($"Wine 键鼠轮询回调出错：{e}");
            }
        }

        private sealed class Subscription(WinePolledInputHandlers handlers) : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
                    Unsubscribe(handlers);
            }
        }
    }
}
