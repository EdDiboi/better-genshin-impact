using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Runtime;
using Fischless.HotkeyCapture;
using Gma.System.MouseKeyHook;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Vanara.PInvoke;

namespace BetterGenshinImpact.Model;

public class MouseHook
{
    public static Dictionary<MouseButtons, MouseHook> AllMouseHooks = [];

    public event EventHandler<KeyPressedEventArgs>? MousePressed = null;

    public event EventHandler<KeyPressedEventArgs>? MouseDownEvent = null;

    public event EventHandler<KeyPressedEventArgs>? MouseUpEvent = null;

    public bool IsHold { get; set; }

    public MouseButtons BindMouse { get; set; } = MouseButtons.Left;

    public bool IsPressed { get; set; }

    public string ConfigPropertyName { get; set; } = string.Empty;

    /// <summary>
    /// 判断游戏是否位于前台：有运行环境时看绑定窗口，没有时按前台进程名判断。
    /// 鼠标钩子由静态字典分发、由 HotKeySettingModel 直接 new，没有可以注入服务的创建入口，
    /// 因此从容器获取 <see cref="GameRuntimeService"/>（L5 类，见 task-context-removal.md 第 4.6 节），每次读取 Current，不缓存运行环境
    /// </summary>
    /// <returns>游戏位于前台时返回 true</returns>
    private static bool IsGameForeground()
    {
        return SystemControl.IsGameForeground(App.GetService<GameRuntimeService>()?.Current?.Window);
    }

    public void MouseDown(object? sender, MouseEventExtArgs e) => ButtonDown(e.Button);

    /// <summary>
    /// 按下鼠标按键。Windows 由全局钩子经 <see cref="MouseDown"/> 调用；Wine 下没有全局钩子，由按键轮询直接调用
    /// </summary>
    public void ButtonDown(MouseButtons button)
    {
        if (!IsGameForeground())
        {
            return;
        }

        if (button != MouseButtons.Left && button != MouseButtons.None && button == BindMouse)
        {
            if (ChatUiHotkeyGuard.ShouldBlockHotkey(ConfigPropertyName))
            {
                return;
            }

            IsPressed = true;
            MouseDownEvent?.Invoke(this, new KeyPressedEventArgs(User32.HotKeyModifiers.MOD_NONE, Keys.None));
            if (IsHold)
            {
                Task.Run(RunAction);
            }
            else
            {
                MousePressed?.Invoke(this, new KeyPressedEventArgs(User32.HotKeyModifiers.MOD_NONE, Keys.None));
                IsPressed = false;
            }
        }
    }

    /// <summary>
    /// 长按持续执行
    /// </summary>
    /// <param name="e"></param>
    private void RunAction()
    {
        lock (this)
        {
            while (IsPressed)
            {
                if (ChatUiHotkeyGuard.ShouldBlockHotkey(ConfigPropertyName))
                {
                    Thread.Sleep(10);
                    continue;
                }

                MousePressed?.Invoke(this, new KeyPressedEventArgs(User32.HotKeyModifiers.MOD_NONE, Keys.None));
            }
        }
    }

    public void MouseUp(object? sender, MouseEventExtArgs e) => ButtonUp(e.Button);

    /// <summary>
    /// 松开鼠标按键，调用方同 <see cref="ButtonDown"/>
    /// </summary>
    public void ButtonUp(MouseButtons button)
    {
        if (button != MouseButtons.Left && button != MouseButtons.None && button == BindMouse)
        {
            IsPressed = false;
            if (IsGameForeground() && !ChatUiHotkeyGuard.ShouldBlockHotkey(ConfigPropertyName))
            {
                MouseUpEvent?.Invoke(this, new KeyPressedEventArgs(User32.HotKeyModifiers.MOD_NONE, Keys.None));
            }
        }
    }

    public void RegisterHotKey(MouseButtons mouseButton)
    {
        BindMouse = mouseButton;
        AllMouseHooks.Add(mouseButton, this);
    }

    public void UnregisterHotKey()
    {
        IsPressed = false;
        IsHold = false;
        // 只有实际登记的对象可以注销；失败的候选与重复清理不能误删原有侧键监听。
        if (AllMouseHooks.TryGetValue(BindMouse, out var owner) && ReferenceEquals(owner, this))
            AllMouseHooks.Remove(BindMouse);
    }

    public void Dispose()
    {
        UnregisterHotKey();
    }
}
