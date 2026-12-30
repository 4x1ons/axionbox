using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Animation;

namespace AxionBox.ImeHudWinUi;

internal sealed partial class HudHost
{
    public void ShowState(
        string state,
        bool logFocus,
        int hintX = 0,
        int hintY = 0,
        int hintDpi = 0,
        int durationMs = 0,
        long targetHwnd = 0,
        string anchorSource = "unknown",
        bool animate = true)
    {
        _content.SetState(state);
        // 每次显示前重读 AppsUseLightTheme，避免缓存停在浅色。
        SyncThemeFromSystem("show");
        ApplyHostChrome();
        PlaceAtCaret(hintX, hintY, hintDpi, targetHwnd, log: logFocus, anchorSource: anchorSource);

        if (logFocus)
        {
            _foregroundBeforeShow = Native.GetForegroundWindow();
            HudLog.Line("show-state=" + state);
            HudLog.Line("hwnd=" + _hwnd.ToInt64());
            HudLog.Line("fg-before=" + _foregroundBeforeShow.ToInt64());
        }

        Native.ShowNoActivate(_hwnd);
        // NOACTIVATE 会把默认 SystemBackdropConfiguration.IsInputActive 打回 false，立刻钉回去。
        _islandBackdrop?.ForceInputActive();
        TryIslandSiteChrome();

        _visible = true;
        _hiding = false;
        _showGeneration++;
        if (animate)
            PlayShow();
        else
        {
            StopAnimations(leaveOpacity: 1);
            _content.Root.Opacity = 1;
        }

        if (logFocus)
        {
            IntPtr fgAfter = Native.GetForegroundWindow();
            HudLog.Line("fg-after=" + fgAfter.ToInt64());
            // 只有 HUD 自己变成前台才算抢焦点。用户切走窗口不算失败。
            HudLog.Line("stole-focus=" + (fgAfter == _hwnd));
        }

        if (animate)
            ArmHideTimer(durationMs);
        else
            Native.KillTimer(_hwnd, new UIntPtr(HideTimerId));
    }

    public void HideNoActivate(bool animate = true)
    {
        Native.KillTimer(_hwnd, new UIntPtr(HideTimerId));
        if (animate)
        {
            BeginHide();
            return;
        }

        StopAnimations(leaveOpacity: 0);
        Native.HideNoActivate(_hwnd);
        _visible = false;
        _hiding = false;
        _content.Root.Opacity = 0;
        HudLog.Line("hide-now");
    }

    /// <summary>
    /// 连续 ShowNoActivate / Hide，每轮核对 GetForegroundWindow。
    /// 走 DispatcherQueueTimer，让 WinUI 有机会 layout，而不是死循环占住 UI 线程。
    /// 循环测试跳过淡入淡出，否则 200 轮会被动画拖死。
    /// </summary>
    public void RunCycleThenExit(int rounds)
    {
        _cycleRounds = Math.Max(1, rounds);
        _cycleIndex = 0;
        _cycleChanged = 0;
        _cycleStolen = 0;
        _cycleForeground = Native.GetForegroundWindow();
        HudLog.Line("cycle-start rounds=" + _cycleRounds
            + " fg=" + _cycleForeground.ToInt64());
        _cycleTimer.Start();
    }

    /// <summary>
    /// 命令行冷启动和 WM_COPYDATA 走同一套解析，避免两套协议分叉。
    /// </summary>
    public void DispatchCommand(string? text)
    {
        if (TranslationPanelProtocol.IsPanelCommand(text))
        {
            Panel.Dispatch(TranslationPanelProtocol.Parse(text));
            return;
        }

        Protocol.Message message = Protocol.Parse(text);
        switch (message.Kind)
        {
            case Protocol.Kind.Settings:
                ShowSettings();
                break;
            case Protocol.Kind.SettingsClose:
                _settings?.CloseForShutdown();
                break;
            case Protocol.Kind.Hide:
                HideNoActivate(animate: true);
                break;
            case Protocol.Kind.Quit:
                CloseHud("copydata-quit");
                break;
            case Protocol.Kind.Ping:
                HudLog.Line("ping");
                break;
            case Protocol.Kind.State:
            {
                int sx = message.X;
                int sy = message.Y;
                string src = message.AnchorSource;
                if (!Protocol.IsRealCaretSource(src) && _caretTracker != null && message.TargetHwnd != 0
                    && _caretTracker.TryResolve(new IntPtr(message.TargetHwnd), out int cx, out int cy, out _, out string trackedSrc))
                {
                    sx = cx;
                    sy = cy;
                    src = trackedSrc;
                }
                ShowState(
                    message.State,
                    logFocus: true,
                    sx,
                    sy,
                    message.Dpi,
                    message.DurationMs,
                    message.TargetHwnd,
                    anchorSource: src,
                    animate: true);
                break;
            }
            case Protocol.Kind.Move:
                MoveTo(message);
                break;
        }
    }

    void ArmHideTimer(int durationMs)
    {
        Native.KillTimer(_hwnd, new UIntPtr(HideTimerId));
        uint ms = (uint)Protocol.ClampDuration(durationMs);
        Native.SetTimer(_hwnd, new UIntPtr(HideTimerId), ms, IntPtr.Zero);
        HudLog.Line("hide-arm-ms=" + ms + " generation=" + _showGeneration);
    }

    /// <summary>
    /// 从当前透明度淡入到 1。连续 STATE 会先停掉正在跑的淡出，避免新芯片被旧 Completed 藏掉。
    /// </summary>
    void PlayShow()
    {
        StopAnimations(leaveOpacity: null);
        _showStoryboard = BuildOpacityStoryboard(1, ShowAnimMs, EasingMode.EaseOut);
        _showStoryboard.Begin();
    }

    /// <summary>
    /// 淡出到 0 再 Hide。Completed 必须对得上当前 generation，否则是过期的隐藏。
    /// </summary>
    void BeginHide()
    {
        if (!_visible || _hiding)
        {
            if (!_visible)
                Native.HideNoActivate(_hwnd);
            return;
        }

        _hiding = true;
        int generation = _showGeneration;
        StopAnimations(leaveOpacity: null);
        _hideStoryboard = BuildOpacityStoryboard(0, HideAnimMs, EasingMode.EaseIn);
        _hideStoryboard.Completed += (_, _) =>
        {
            if (generation != _showGeneration)
            {
                HudLog.Line("hide-completed-stale generation=" + generation
                    + " current=" + _showGeneration);
                return;
            }
            Native.HideNoActivate(_hwnd);
            _visible = false;
            _hiding = false;
            _content.Root.Opacity = 0;
            HudLog.Line("hide-now generation=" + generation);
        };
        _hideStoryboard.Begin();
        HudLog.Line("hide-begin generation=" + generation);
    }

    Storyboard BuildOpacityStoryboard(double to, int milliseconds, EasingMode easingMode)
    {
        var animation = new DoubleAnimation
        {
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(milliseconds)),
            EasingFunction = new QuadraticEase { EasingMode = easingMode }
        };
        Storyboard.SetTarget(animation, _content.Root);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        return storyboard;
    }

    void StopAnimations(double? leaveOpacity)
    {
        double current = _content.Root.Opacity;
        try { _showStoryboard?.Stop(); } catch { }
        try { _hideStoryboard?.Stop(); } catch { }
        _showStoryboard = null;
        _hideStoryboard = null;
        _content.Root.Opacity = leaveOpacity ?? current;
    }
}
