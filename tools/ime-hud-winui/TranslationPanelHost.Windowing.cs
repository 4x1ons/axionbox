using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace AxionBox.ImeHudWinUi;

internal sealed partial class TranslationPanelHost
{
    void OnContentLoadedForBackdrop(object sender, RoutedEventArgs e)
    {
        _content.Root.Loaded -= OnContentLoadedForBackdrop;
        if (!ShouldApplyIslandBackdrop)
        {
            HudLog.Line("translation-island-backdrop=skip"
                + " transparency=" + Native.TransparencyEnabled()
                + " high-contrast=" + Native.HighContrastEnabled());
            TryIslandSiteChrome();
            return;
        }
        HudLog.Line("translation-island-backdrop-schedule kind=Acrylic.Default");
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, ApplyIslandBackdrop);
    }

    void ApplyIslandBackdrop()
    {
        if (_backdropApplied || _closing || _disposed)
            return;
        if (!ShouldApplyIslandBackdrop)
        {
            HudLog.Line("translation-island-backdrop-apply-skip transparency=" + Native.TransparencyEnabled()
                + " high-contrast=" + Native.HighContrastEnabled());
            ApplyHostChrome();
            return;
        }
        _backdropApplied = true;

        HudLog.Line("translation-island-backdrop-begin=Acrylic"
            + " supported=" + IslandSystemBackdrop.IsSupported()
            + " high-contrast=" + Native.HighContrastEnabled());
        try
        {
            if (!IslandSystemBackdrop.IsSupported())
            {
                HudLog.Line("translation-island-backdrop-skip-unsupported");
                _backdropApplied = false;
                ApplyHostChrome();
                return;
            }

            // 跟芯片同一套 Composition Controller。不要 Thin，不要默认 DesktopAcrylicBackdrop。
            _islandBackdrop = new IslandSystemBackdrop();
            _xamlSource.SystemBackdrop = _islandBackdrop;
            _islandBackdrop.ForceInputActive();
            _islandBackdrop.SyncTheme(Native.AppsUseDarkMode());
            HudLog.Line("translation-island-backdrop-ok=" + _islandBackdrop.GetType().Name
                + " kind=Acrylic"
                + " current=" + (_xamlSource.SystemBackdrop?.GetType().Name ?? "null")
                + " recipe=Acrylic.Default");
            TryIslandSiteChrome();
            // OnTargetConnected 可能还没跑完，下一个 tick 再钉一次激活态和站点 chrome。
            _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (_closing || _disposed)
                    return;
                _islandBackdrop?.ForceInputActive();
                TryIslandSiteChrome();
            });
        }
        catch (Exception ex)
        {
            HudLog.Line("translation-island-backdrop-failed=" + ex);
            _islandBackdrop = null;
            _backdropApplied = false;
        }
    }

    void SyncIslandBackdropWithTransparency()
    {
        if (ShouldApplyIslandBackdrop)
        {
            if (!_backdropApplied)
                ApplyIslandBackdrop();
            else
                _islandBackdrop?.ForceInputActive();
            return;
        }

        if (!_backdropApplied && _xamlSource.SystemBackdrop == null)
            return;
        try
        {
            _xamlSource.SystemBackdrop = null;
            HudLog.Line("translation-island-backdrop-cleared");
        }
        catch (Exception ex)
        {
            HudLog.Line("translation-island-backdrop-clear-failed=" + ex.GetType().Name);
        }
        _islandBackdrop = null;
        _backdropApplied = false;
    }

    void OnColorValuesChanged(UISettings sender, object args)
    {
        _dispatcher.TryEnqueue(() => SyncThemeFromSystem("ColorValuesChanged"));
    }

    void ApplyHostChrome(bool? dark = null)
    {
        Native.ApplyDwmChrome(_hwnd, dark, HostBackdrop);
        TryIslandSiteChrome(dark);
    }

    /// <summary>
    /// 跟芯片同一套：圆角只打在宿主 HWND 上，DWMWCP_ROUNDSMALL。
    /// 给 Island 子 HWND 再打一次 chrome 只是可选尝试，读回 0 不算失败。
    /// 不要 SetWindowRgn，不要 Acrylic Thin。
    /// </summary>
    void TryIslandSiteChrome(bool? dark = null)
    {
        if (_closing || _disposed)
            return;

        bool useDark = dark ?? Native.AppsUseDarkMode();
        bool highContrast = Native.HighContrastEnabled();
        int hostCorner = Native.QueryDwmCorner(_hwnd);
        if (_islandSiteLogged.Add(_hwnd.ToInt64()))
        {
            HudLog.Line("translation-host-chrome hwnd=" + _hwnd.ToInt64()
                + " corner=" + hostCorner
                + " expected=" + (highContrast ? "none" : "roundsmall")
                + " host-backdrop=" + HostBackdrop
                + " island-backdrop=" + ShouldApplyIslandBackdrop);
        }

        void ApplyOne(IntPtr hwnd, string source)
        {
            if (hwnd == IntPtr.Zero || hwnd == _hwnd)
                return;
            string className = Native.GetWindowClassName(hwnd);
            if (!Native.IsIslandVisualSite(className))
                return;
            Native.ApplyIslandSiteChrome(hwnd, useDark);
            long key = hwnd.ToInt64();
            if (!_islandSiteLogged.Add(key))
                return;
            int actual = Native.QueryDwmCorner(hwnd);
            HudLog.Line("translation-island-site-chrome source=" + source
                + " hwnd=" + key
                + " class=" + className
                + " requested=" + (highContrast ? "none" : "roundsmall")
                + " actual=" + actual
                + " accepted=" + (actual == (highContrast ? Native.DWMWCP_DONOTROUND : Native.DWMWCP_ROUNDSMALL))
                + " optional=True"
                + " dark=" + useDark);
        }

        try
        {
            var bridge = _xamlSource?.SiteBridge;
            if (bridge != null)
                ApplyOne(Win32Interop.GetWindowFromWindowId(bridge.WindowId), "site-bridge");
        }
        catch (Exception ex)
        {
            HudLog.Line("translation-island-site-bridge-failed=" + ex.GetType().Name);
        }

        Native.ForEachChildWindow(_hwnd, child => ApplyOne(child, "enum-child"));
    }

    void RegisterForegroundListener()
    {
        try
        {
            _foregroundHook = Native.SetWinEventHook(
                Native.EVENT_SYSTEM_FOREGROUND,
                Native.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                Native.WINEVENT_OUTOFCONTEXT);
        }
        catch (Exception ex)
        {
            _foregroundHook = IntPtr.Zero;
            HudLog.Line("translation-foreground-hook-failed=" + ex.GetType().Name);
            return;
        }

        GC.KeepAlive(_winEventProc);
        HudLog.Line("translation-foreground-hook hwnd=" + _hwnd.ToInt64()
            + " hook=" + _foregroundHook.ToInt64()
            + " ok=" + (_foregroundHook != IntPtr.Zero));
    }

    void UnregisterForegroundListener()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            try { Native.UnhookWinEvent(_foregroundHook); } catch { }
            HudLog.Line("translation-foreground-unhook=" + _foregroundHook.ToInt64());
            _foregroundHook = IntPtr.Zero;
        }
    }

    void RegisterOutsideClickListener()
    {
        try
        {
            _mouseHook = Native.SetWindowsHookExW(
                Native.WH_MOUSE_LL,
                _mouseHookProc,
                Native.GetModuleHandle(null),
                0);
        }
        catch (Exception ex)
        {
            _mouseHook = IntPtr.Zero;
            HudLog.Line("translation-mouse-hook-failed=" + ex.GetType().Name);
            return;
        }

        GC.KeepAlive(_mouseHookProc);
        HudLog.Line("translation-mouse-hook hwnd=" + _hwnd.ToInt64()
            + " hook=" + _mouseHook.ToInt64()
            + " ok=" + (_mouseHook != IntPtr.Zero));
    }

    void UnregisterOutsideClickListener()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            try { Native.UnhookWindowsHookEx(_mouseHook); } catch { }
            HudLog.Line("translation-mouse-unhook=" + _mouseHook.ToInt64());
            _mouseHook = IntPtr.Zero;
        }
    }

    // 低级鼠标钩子：尽快 CallNextHookEx，不要在这里 Hide。
    IntPtr OnMouseHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= Native.HC_ACTION
            && Native.IsMouseButtonDown(wParam.ToInt32())
            && _visible
            && !_pinned
            && !_closing
            && !_disposed
            && Volatile.Read(ref _menuOpen) == 0
            && Native.TryReadLowLevelMousePoint(lParam, out Native.POINT pt))
        {
            int epoch = Volatile.Read(ref _dismissEpoch);
            _dispatcher.TryEnqueue(() => OnOutsideClick(pt, epoch));
        }

        return Native.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    void OnOutsideClick(Native.POINT pt, int epoch)
    {
        if (_closing || _disposed)
            return;
        if (epoch != Volatile.Read(ref _dismissEpoch))
            return;
        if (!_visible || Volatile.Read(ref _menuOpen) != 0)
            return;

        bool hits = Native.PointHitsWindow(_hwnd, pt);
        if (!TranslationPanelDismiss.ShouldHideOnOutsideClick(_visible, _pinned, hits))
            return;

        HudLog.Line("translation-dismiss reason=outside-click"
            + " x=" + pt.X
            + " y=" + pt.Y
            + " hits=" + hits
            + " pinned=" + _pinned);
        Hide();
    }

    // 钩子线程：只排队，不碰 UI 对象。
    void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (eventType != Native.EVENT_SYSTEM_FOREGROUND)
            return;
        // OBJID_WINDOW = 0。子对象噪声丢掉。
        if (idObject != 0)
            return;
        if (_closing || _disposed)
            return;

        if (Volatile.Read(ref _menuOpen) != 0)
            return;

        int epoch = Volatile.Read(ref _dismissEpoch);
        _dispatcher.TryEnqueue(() => OnForegroundChanged(hwnd, epoch, "foreground"));
    }

    void OnForegroundChanged(IntPtr hwnd, int epoch, string reason)
    {
        if (_closing || _disposed)
            return;
        if (epoch != Volatile.Read(ref _dismissEpoch))
            return;
        if (!_visible)
            return;

        if (hwnd == IntPtr.Zero)
            hwnd = Native.GetForegroundWindow();

        bool known = hwnd != IntPtr.Zero && Native.IsWindow(hwnd);
        bool belongs = Native.BelongsToWindow(_hwnd, hwnd);
        // 打开瞬间前台仍是编辑器，包括它的子控件。点到面板或其他窗口后快照才作废。
        if (!belongs && IsOpenForeground(hwnd))
        {
            HudLog.Line("translation-dismiss-skip reason=open-fg"
                + " source=" + reason
                + " fg=" + hwnd.ToInt64()
                + " open-fg=" + _openForeground.ToInt64());
            return;
        }

        // hwnd=0 或无效窗口不能清快照，否则下一发编辑器前台会被当成新失焦。
        if (belongs || (known && !IsOpenForeground(hwnd)))
            _openForeground = IntPtr.Zero;

        if (!TranslationPanelDismiss.ShouldHide(_visible, _pinned, known, belongs, Volatile.Read(ref _menuOpen) != 0))
            return;

        HudLog.Line("translation-dismiss reason=" + reason
            + " fg=" + hwnd.ToInt64()
            + " class=" + Native.GetWindowClassName(hwnd)
            + " belongs=" + belongs
            + " pinned=" + _pinned);
        Hide();
    }

    bool IsOpenForeground(IntPtr hwnd)
    {
        if (_openForeground == IntPtr.Zero || hwnd == IntPtr.Zero)
            return false;
        if (hwnd == _openForeground)
            return true;
        return Native.BelongsToWindow(_openForeground, hwnd);
    }

    static IntPtr RootWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return IntPtr.Zero;
        try
        {
            IntPtr root = Native.GetAncestor(hwnd, Native.GA_ROOT);
            if (root != IntPtr.Zero)
                return root;
        }
        catch
        {
        }
        return hwnd;
    }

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
            if (err != 1410)
                throw new InvalidOperationException("翻译面板 RegisterClassExW 失败: " + err);
        }
    }

    IntPtr CreatePopup()
    {
        int dpi = Native.GetSystemDpi();
        int width = Native.DipToPx(360, dpi);
        int height = Native.DipToPx(240, dpi);

        // 可点击面板：TOPMOST + TOOLWINDOW，不要 NOACTIVATE，不要 TRANSPARENT。
        return Native.CreateWindowExW(
            Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST,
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
            HudLog.Line("translation-island-resize-failed=" + ex.GetType().Name + " " + ex.Message);
        }
    }

    IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Native.WM_CLOSE:
                Hide();
                return IntPtr.Zero;
            case Native.WM_ACTIVATE:
                // ShowNoActivate 本身不会让面板变成前台；真正失焦是之后点到别的窗口。
                if (Native.LoWord(wParam) == Native.WA_INACTIVE)
                    OnForegroundChanged(lParam, Volatile.Read(ref _dismissEpoch), "activate");
                break;
            case Native.WM_KEYDOWN:
                if (wParam.ToInt32() == Native.VK_ESCAPE)
                {
                    Hide();
                    HudLog.Line("translation-esc");
                    return IntPtr.Zero;
                }
                break;
            case Native.WM_SETTINGCHANGE:
            case Native.WM_THEMECHANGED:
            case Native.WM_DWMCOLORIZATIONCOLORCHANGED:
                SyncThemeFromSystem("panel-" + msg);
                break;
            case Native.WM_DPICHANGED:
                HandleDpiChanged(wParam, lParam);
                return IntPtr.Zero;
            case Native.WM_SIZE:
            case Native.WM_MOVE:
                ResizeIsland();
                // 钉住后拖动也要记下矩形，关闭再 OPEN 才能回到拖完的位置。
                if (_pinned)
                    RememberCurrentRectIfPinned();
                break;
            case Native.WM_DESTROY:
                // 面板销毁不能 PostQuitMessage，否则会把 IME 芯片进程一起带走。
                return IntPtr.Zero;
        }
        return Native.DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    void HandleDpiChanged(IntPtr wParam, IntPtr lParam)
    {
        int dpi = Native.HiWord(wParam);
        HudLog.Line("translation-dpi-changed=" + dpi);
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
    }

    void DetachIsland(string reason)
    {
        HudLog.Line("translation-island-detach-begin=" + reason);
        try
        {
            if (_xamlSource.SystemBackdrop != null)
                _xamlSource.SystemBackdrop = null;
        }
        catch (Exception ex)
        {
            HudLog.Line("translation-island-backdrop-clear-failed=" + ex.GetType().Name);
        }
        _islandBackdrop = null;
        _islandSiteLogged.Clear();
        try { _xamlSource.Content = null; } catch { }
        try { _xamlSource.Dispose(); } catch (Exception ex)
        {
            HudLog.Line("translation-island-dispose-failed=" + ex.GetType().Name);
        }
    }
}
