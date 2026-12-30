using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace AxionBox.ImeHudWinUi;

internal sealed partial class HudHost
{
    void RegisterClass()
    {
        var wc = new Native.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
            style = Native.CS_HREDRAW | Native.CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = Native.GetModuleHandle(null),
            hCursor = Native.LoadCursor(IntPtr.Zero, Native.IDC_ARROW),
            hbrBackground = IntPtr.Zero,
            lpszClassName = ClassName
        };
        ushort atom = Native.RegisterClassExW(ref wc);
        if (atom == 0)
        {
            int err = Marshal.GetLastWin32Error();
            // 1410 = ERROR_CLASS_ALREADY_EXISTS，重复跑时可以继续用。
            if (err != 1410)
                throw new InvalidOperationException("RegisterClassExW 失败: " + err);
        }
    }

    IntPtr CreatePopup()
    {
        int dpi = Native.GetSystemDpi();
        int width = Native.DipToPx(WidthDip, dpi);
        int height = Native.DipToPx(HeightDip, dpi);

        return Native.CreateWindowExW(
            Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST,
            ClassName,
            WindowTitle,
            Native.WS_POPUP,
            -32000,
            -32000,
            width,
            height,
            IntPtr.Zero,
            IntPtr.Zero,
            Native.GetModuleHandle(null),
            IntPtr.Zero);
    }

    /// <summary>
    /// 芯片跟 caret：默认落在锚点下方，下方不够翻到上方。显示期间不持续跟踪。
    /// anchorSource 是 AHK 的报告来源：real 表示真光标，其余是退化锚点。
    /// 日志必须写清楚，否则线上看不出“已经从光标退化到窗口底部”。
    /// </summary>
    void PlaceAtCaret(int hintX, int hintY, int hintDpi, long targetHwnd = 0, bool log = false, string anchorSource = "unknown")
    {
        Anchor.Result anchor = Anchor.Locate(hintX, hintY, targetHwnd);
        int dpi = hintDpi > 0 ? hintDpi : Native.GetDpiForPoint(anchor.X, anchor.Y);
        if (dpi <= 0)
            dpi = Native.GetSystemDpi();

        int width = Native.DipToPx(WidthDip, dpi);
        int height = Native.DipToPx(HeightDip, dpi);
        int gap = Native.DipToPx(AnchorGapDip, dpi);

        int x;
        int y;
        if (anchor.Ok)
        {
            x = anchor.X - width / 2;
            y = anchor.Y + gap;
            Native.RECT work = Native.GetWorkAreaFromPoint(anchor.X, anchor.Y);
            if (y + height > work.Bottom - 8)
                y = anchor.Y - Math.Max(12, anchor.Height) - height - gap;
            if (y < work.Top + 8)
                y = work.Top + 8;
            if (x + width > work.Right - 8)
                x = work.Right - 8 - width;
            if (x < work.Left + 8)
                x = work.Left + 8;
        }
        else
        {
            IntPtr target = targetHwnd == 0 ? IntPtr.Zero : new IntPtr(targetHwnd);
            if (!Native.TryGetWindowWorkArea(target, out Native.RECT work))
                work = Native.GetPrimaryWorkArea();
            x = work.Left + Math.Max(0, (work.Width - width) / 2);
            y = work.Top + Math.Max(0, (int)(work.Height * 0.82) - height / 2);
            anchor = new Anchor.Result
            {
                Source = target == IntPtr.Zero || !Native.IsWindow(target)
                    ? "fallback"
                    : "target-monitor-fallback"
            };
        }

        Native.SetWindowPos(
            _hwnd,
            Native.HWND_TOPMOST,
            x,
            y,
            width,
            height,
            Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        if (log)
        {
            bool realCaret = Protocol.IsRealCaretSource(anchorSource);
            HudLog.Line("place source=" + (string.IsNullOrEmpty(anchor.Source) ? "fallback" : anchor.Source)
                + " anchor=" + (string.IsNullOrEmpty(anchorSource) ? "unknown" : anchorSource)
                + " real=" + (realCaret ? 1 : 0)
                + " target-hwnd=0x" + targetHwnd.ToString("X")
                + " x=" + x + " y=" + y
                + " dpi=" + dpi
                + " size=" + width + "x" + height);
            // 退化锚点必须显式告警：这正是“提示不跟光标”的现场。
            if (!realCaret)
                HudLog.Line("anchor-degraded anchor=" + anchorSource
                    + " hint=" + hintX + "," + hintY
                    + " placed=" + x + "," + y);
        }
        ResizeIsland();
    }

    void ResizeIsland()
    {
        if (!Native.GetClientRect(_hwnd, out Native.RECT client))
            return;
        try
        {
            _xamlSource.SiteBridge?.MoveAndResize(new RectInt32(
                0,
                0,
                Math.Max(1, client.Width),
                Math.Max(1, client.Height)));
            TryIslandSiteChrome();
        }
        catch (Exception ex)
        {
            HudLog.Line("island-resize-failed=" + ex.GetType().Name + " " + ex.Message);
        }
    }

    IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_tray?.HandleMessage(msg, wParam, lParam) == true) return IntPtr.Zero;
        if (_themeHosted?.HandleWindowMessage(msg, wParam) == true) return IntPtr.Zero;
        switch (msg)
        {
            case Native.WM_MOUSEACTIVATE:
                return new IntPtr(Native.MA_NOACTIVATE);
            case Native.WM_NCACTIVATE:
                return IntPtr.Zero;
            case Native.WM_NCHITTEST:
                return new IntPtr(Native.HTTRANSPARENT);
            case Native.WM_TIMER:
                uint timerId = (uint)wParam.ToInt64();
                if (timerId == QuitTimerId)
                    CloseHud("timer");
                else if (timerId == BackdropTimerId)
                {
                    Native.KillTimer(_hwnd, new UIntPtr(BackdropTimerId));
                    ApplyIslandBackdrop();
                }
                else if (timerId == HideTimerId)
                {
                    Native.KillTimer(_hwnd, new UIntPtr(HideTimerId));
                    HudLog.Line("hide-timeout generation=" + _showGeneration);
                    BeginHide();
                }
                return IntPtr.Zero;
            case Native.WM_SETTINGCHANGE:
                HudLog.Line("settingchange=" + (Native.PtrToString(lParam) ?? ""));
                SyncThemeFromSystem("WM_SETTINGCHANGE");
                break;
            case Native.WM_THEMECHANGED:
                SyncThemeFromSystem("WM_THEMECHANGED");
                break;
            case Native.WM_DWMCOLORIZATIONCOLORCHANGED:
                SyncThemeFromSystem("WM_DWMCOLORIZATIONCOLORCHANGED");
                break;
            case Native.WM_POWERBROADCAST:
                if (wParam.ToInt32() == Native.PBT_APMRESUMEAUTOMATIC
                    || wParam.ToInt32() == Native.PBT_APMRESUMESUSPEND)
                {
                    HudLog.Line("resume wparam=" + wParam.ToInt32());
                    SyncThemeFromSystem("resume");
                    _themeHosted?.OnPowerResume();
                }
                break;
            case Native.WM_DPICHANGED:
                HandleDpiChanged(wParam, lParam);
                return IntPtr.Zero;
            case Native.WM_SIZE:
            case Native.WM_MOVE:
                ResizeIsland();
                break;
            case Native.WM_COPYDATA:
                HandleCopyData(lParam);
                return new IntPtr(1);
            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    void HandleDpiChanged(IntPtr wParam, IntPtr lParam)
    {
        int dpi = Native.HiWord(wParam);
        HudLog.Line("dpi-changed=" + dpi);
        if (lParam != IntPtr.Zero)
        {
            var rect = Marshal.PtrToStructure<Native.RECT>(lParam);
            Native.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                rect.Left,
                rect.Top,
                rect.Width,
                rect.Height,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }
        ResizeIsland();
        _tray?.RefreshForDpi(dpi);
    }

    void HandleCopyData(IntPtr lParam)
    {
        string? text = Native.ReadCopyData(lParam);
        // 不落原文 / 译文：面板数据显示的就是整段翻译内容，而这行会写三个位置。
        HudLog.Line("copydata=" + Protocol.Describe(text));
        // 部署自检：新协议一定带第 8 段来源；这里只观测，不参与决策。
        Protocol.Message observed = Protocol.Parse(text);
        HudLog.Info(
            "hud-message",
            "kind=" + observed.Kind
            + " anchor=" + (string.IsNullOrEmpty(observed.AnchorSource) ? "unknown" : observed.AnchorSource)
            + " real=" + (Protocol.IsRealCaretSource(observed.AnchorSource) ? 1 : 0));
        DispatchCommand(text);
    }

    void CloseHud(string reason)
    {
        if (_closing)
            return;
        _closing = true;
        try { _cycleTimer.Stop(); } catch { }
        Native.KillTimer(_hwnd, new UIntPtr(QuitTimerId));
        Native.KillTimer(_hwnd, new UIntPtr(BackdropTimerId));
        Native.KillTimer(_hwnd, new UIntPtr(HideTimerId));
        StopAnimations(leaveOpacity: 0);
        HudLog.Line("closing=" + reason);
        if (reason is not ("cycle-ok" or "cycle-focus"))
            HudLog.Line("pass=1");

        // SystemBackdrop 必须在 HWND 还活着时拆掉。Destroy 后再 Dispose Island 会 native AV。
        try { _panel?.Dispose(); } catch { }
        _panel = null;
        try { _settings?.CloseForShutdown(); } catch { }
        _settings = null;
        try { _rpcServer?.Dispose(); } catch { }
        _rpcServer = null;
        try { _findMouse?.Dispose(); } catch { }
        _findMouse = null;
        try { _sceneAutoSwitch?.Dispose(); } catch { }
        _sceneAutoSwitch = null;
        try { _themeHosted?.Dispose(); } catch { }
        _themeHosted = null;
        try { _caretTracker?.Dispose(); } catch { }
        _caretTracker = null;
        try { _tray?.Dispose(); } catch { }
        _tray = null;
        DetachIsland("close");
        if (Native.IsWindow(_hwnd))
            Native.DestroyWindow(_hwnd);
        HudLog.Line("hwnd-destroyed");
        try { Application.Current?.Exit(); } catch { }
    }

    void DetachIsland(string reason)
    {
        HudLog.Line("island-detach-begin=" + reason);
        try
        {
            if (_xamlSource.SystemBackdrop != null)
                _xamlSource.SystemBackdrop = null;
            HudLog.Line("island-backdrop-cleared");
        }
        catch (Exception ex)
        {
            HudLog.Line("island-backdrop-clear-failed=" + ex.GetType().Name);
        }

        _islandBackdrop = null;
        _islandSiteLogged.Clear();
        try
        {
            _xamlSource.Content = null;
            HudLog.Line("island-content-cleared");
        }
        catch (Exception ex)
        {
            HudLog.Line("island-content-clear-failed=" + ex.GetType().Name);
        }

        try
        {
            _xamlSource.Dispose();
            HudLog.Line("island-disposed");
        }
        catch (Exception ex)
        {
            HudLog.Line("island-dispose-failed=" + ex.GetType().Name);
        }
    }
}
