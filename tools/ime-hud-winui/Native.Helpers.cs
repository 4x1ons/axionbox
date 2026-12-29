using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace AxionBox.ImeHudWinUi;

internal static partial class Native
{
    public static void TryEnablePerMonitorV2()
    {
        try
        {
            SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
        catch
        {
        }
    }

    public static int GetSystemDpi()
    {
        IntPtr hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero)
            return 96;
        try
        {
            int dpi = GetDeviceCaps(hdc, LOGPIXELSX);
            return dpi > 0 ? dpi : 96;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    public static int DipToPx(double dip, int dpi)
    {
        if (dpi <= 0)
            dpi = 96;
        return (int)Math.Round(dip * dpi / 96.0);
    }

    public static RECT GetPrimaryWorkArea()
    {
        RECT rect = default;
        SystemParametersInfo(SPI_GETWORKAREA, 0, out rect, 0);
        return rect;
    }

    public static bool TryGetWindowWorkArea(IntPtr hwnd, out RECT work)
    {
        work = default;
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
            return false;
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero)
            return false;
        MONITORINFO info = new() { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
            return false;
        work = info.rcWork;
        return work.Width > 0 && work.Height > 0;
    }

    public static RECT GetWorkAreaFromPoint(int x, int y)
    {
        var pt = new POINT { X = x, Y = y };
        IntPtr monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
            return info.rcWork;
        return GetPrimaryWorkArea();
    }

    /// <summary>
    /// 只报告“现在”的光标，不能当成快捷键按下时的 MouseAtHotkey。
    /// </summary>
    public static POINT GetCursorPos()
    {
        return TryGetCursorPos(out POINT pt) ? pt : default;
    }

    public static bool TryReadLowLevelMousePoint(IntPtr lParam, out POINT pt)
    {
        pt = default;
        if (lParam == IntPtr.Zero)
            return false;
        try
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            pt = info.pt;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 只在调用方明确要求时读 Unicode 文本。失败返回 null，不抛。
    /// 不能把剪贴板内容当成当前选区或鼠标下文本。
    /// </summary>
    public static string? TryReadClipboardUnicode(IntPtr owner)
    {
        try
        {
            if (!IsClipboardFormatAvailable(CF_UNICODETEXT))
                return null;
            if (!OpenClipboard(owner))
                return null;
            try
            {
                IntPtr handle = GetClipboardData(CF_UNICODETEXT);
                if (handle == IntPtr.Zero)
                    return null;
                IntPtr data = GlobalLock(handle);
                if (data == IntPtr.Zero)
                    return null;
                try
                {
                    string? text = Marshal.PtrToStringUni(data);
                    return text;
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }
            finally
            {
                CloseClipboard();
            }
        }
        catch (Exception ex)
        {
            HudLog.Line("clipboard-read-failed=" + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// 只在调用方明确要求时写 Unicode 文本。失败返回 false，不抛。
    /// 成功后剪贴板接管分配的内存，不要 GlobalFree。
    /// 空串 / 占位文案不要走到这里。
    /// </summary>
    public static bool TryWriteClipboardUnicode(IntPtr owner, string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        try
        {
            if (!OpenClipboard(owner))
                return false;
            try
            {
                if (!EmptyClipboard())
                    return false;

                int bytes = (text.Length + 1) * 2;
                IntPtr handle = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(uint)bytes);
                if (handle == IntPtr.Zero)
                    return false;

                IntPtr data = GlobalLock(handle);
                if (data == IntPtr.Zero)
                {
                    GlobalFree(handle);
                    return false;
                }

                try
                {
                    Marshal.Copy(text.ToCharArray(), 0, data, text.Length);
                    Marshal.WriteInt16(data, text.Length * 2, 0);
                }
                finally
                {
                    GlobalUnlock(handle);
                }

                // SetClipboardData 成功后内存归系统，失败才自己释放。
                if (SetClipboardData(CF_UNICODETEXT, handle) == IntPtr.Zero)
                {
                    GlobalFree(handle);
                    return false;
                }
                return true;
            }
            finally
            {
                CloseClipboard();
            }
        }
        catch (Exception ex)
        {
            HudLog.Line("clipboard-write-failed=" + ex.GetType().Name);
            return false;
        }
    }

    public static int GetDpiForPoint(int x, int y)
    {
        var pt = new POINT { X = x, Y = y };
        IntPtr monitor = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            try
            {
                if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
                    return (int)dpiX;
            }
            catch { }
        }
        return GetSystemDpi();
    }

    public static int HiWord(IntPtr value) =>
        unchecked((short)((value.ToInt64() >> 16) & 0xFFFF));

    public static int LoWord(IntPtr value) =>
        unchecked((short)(value.ToInt64() & 0xFFFF));

    /// <summary>
    /// hwnd 是 root 本身，或 Island / InputSite 这种子窗口。
    /// 点面板标题栏、正文、按钮时前台可能是子 HWND，不能当成“失焦”。
    /// </summary>
    public static bool BelongsToWindow(IntPtr root, IntPtr hwnd)
    {
        if (root == IntPtr.Zero || hwnd == IntPtr.Zero)
            return false;
        if (hwnd == root)
            return true;

        try
        {
            if (GetAncestor(hwnd, GA_ROOT) == root)
                return true;
        }
        catch
        {
        }

        IntPtr current = hwnd;
        for (int i = 0; i < 16 && current != IntPtr.Zero; i++)
        {
            if (current == root)
                return true;
            try
            {
                current = GetParent(current);
            }
            catch
            {
                break;
            }
        }
        return false;
    }

    /// <summary>
    /// 点是否落在 root 窗口矩形或它的子 HWND 上。
    /// 同一应用里点别处不会换前台，前台钩子看不到；外面点击必须用这个。
    /// </summary>
    public static bool PointHitsWindow(IntPtr root, POINT pt)
    {
        if (root == IntPtr.Zero)
            return false;

        try
        {
            if (GetWindowRect(root, out RECT rect) && PtInRect(ref rect, pt))
                return true;
        }
        catch
        {
        }

        try
        {
            return BelongsToWindow(root, WindowFromPoint(pt));
        }
        catch
        {
            return false;
        }
    }

    public static bool IsMouseButtonDown(int msg)
    {
        return msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN;
    }

    public static string? PtrToString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero)
            return null;
        return Marshal.PtrToStringUni(ptr);
    }

    /// <summary>
    /// 只跟「默认应用模式」，不跟任务栏用的 Windows 模式。
    /// </summary>
    public static bool AppsUseDarkMode()
    {
        return ReadPersonalizeDword("AppsUseLightTheme", fallback: 1) == 0;
    }

    public static bool TaskbarUsesDarkMode() => ReadPersonalizeDword("SystemUsesLightTheme", fallback: 1) == 0;

    public static bool TransparencyEnabled()
    {
        return ReadPersonalizeDword("EnableTransparency", fallback: 1) == 1;
    }

    public static bool HighContrastEnabled()
    {
        try
        {
            var hc = new HIGHCONTRAST
            {
                cbSize = (uint)Marshal.SizeOf<HIGHCONTRAST>()
            };
            if (SystemParametersInfoHighContrast(SPI_GETHIGHCONTRAST, hc.cbSize, ref hc, 0))
                return (hc.dwFlags & HCF_HIGHCONTRASTON) != 0;
        }
        catch
        {
        }
        return false;
    }

    public static string GetWindowClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return "";
        var sb = new StringBuilder(256);
        int n = GetClassNameW(hwnd, sb, sb.Capacity);
        return n > 0 ? sb.ToString() : "";
    }

    public static bool IsIslandVisualSite(string className)
    {
        return className is "Microsoft.UI.Content.DesktopChildSiteBridge"
            or "InputSiteWindowClass";
    }

    public static int QueryDwmCorner(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return -1;
        try
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, out int value, sizeof(int)) == 0)
                return value;
        }
        catch
        {
        }
        return -1;
    }

    public static void ForEachTopLevelWindow(Action<IntPtr> action)
    {
        var windows = new List<IntPtr>();
        EnumWindowsProc callback = (hWnd, _) =>
        {
            windows.Add(hWnd);
            return true;
        };
        try
        {
            EnumWindows(callback, IntPtr.Zero);
        }
        catch
        {
            return;
        }
        GC.KeepAlive(callback);
        foreach (IntPtr hwnd in windows)
            action(hwnd);
    }

    public static void ForEachChildWindow(IntPtr parent, Action<IntPtr> action)
    {
        if (parent == IntPtr.Zero)
            return;

        var children = new List<IntPtr>();
        EnumWindowsProc callback = (hWnd, _) =>
        {
            children.Add(hWnd);
            return true;
        };
        try
        {
            EnumChildWindows(parent, callback, IntPtr.Zero);
        }
        catch
        {
            return;
        }
        GC.KeepAlive(callback);
        foreach (IntPtr child in children)
            action(child);
    }

    static int ReadPersonalizeDword(string name, int fallback)
    {
        try
        {
            object? value = Registry.GetValue(PersonalizeKey, name, fallback);
            return value is int i ? i : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    public static void DisableDropShadow(IntPtr hwnd)
    {
        try
        {
            IntPtr style = GetClassLongPtr(hwnd, GCL_STYLE);
            long next = style.ToInt64() & ~CS_DROPSHADOW;
            if (next == style.ToInt64())
                return;
            SetClassLongPtr(hwnd, GCL_STYLE, new IntPtr(next));
        }
        catch
        {
        }
    }

    public static void SyncWindowTitleTheme(IntPtr hwnd)
    {
        int dark = AppsUseDarkMode() ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    public static void ApplyDwmChrome(IntPtr hwnd, bool? dark = null, int? backdrop = null)
    {
        if (hwnd == IntPtr.Zero)
            return;

        bool useDark = dark ?? AppsUseDarkMode();
        int backdropType = backdrop ?? DWMSBT_TRANSIENTWINDOW;

        try
        {
            int darkMode = useDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        }
        catch { }

        try
        {
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType, sizeof(int));
        }
        catch { }

        try
        {
            int corner = HighContrastEnabled() ? DWMWCP_DONOTROUND : DWMWCP_ROUNDSMALL;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }
        catch { }

        try
        {
            int border = DWMWA_COLOR_DEFAULT;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        }
        catch { }

        try
        {
            var margins = new MARGINS
            {
                cxLeftWidth = -1,
                cxRightWidth = -1,
                cyTopHeight = -1,
                cyBottomHeight = -1
            };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }
        catch { }

        DisableDropShadow(hwnd);
    }

    /// <summary>
    /// 可选：给 Island 站点 HWND 再打一次 DWM chrome。
    /// 实测子窗口不接受 ROUNDSMALL，真正裁圆的是宿主。不要 SetWindowRgn。
    /// </summary>
    public static void ApplyIslandSiteChrome(IntPtr hwnd, bool? dark = null)
    {
        if (hwnd == IntPtr.Zero)
            return;
        if (!IsIslandVisualSite(GetWindowClassName(hwnd)))
            return;

        bool useDark = dark ?? AppsUseDarkMode();
        int backdropType = DWMSBT_NONE;
        int corner = HighContrastEnabled() ? DWMWCP_DONOTROUND : DWMWCP_ROUNDSMALL;

        try
        {
            int darkMode = useDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        }
        catch { }

        try
        {
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropType, sizeof(int));
        }
        catch { }

        try
        {
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        }
        catch { }

        try
        {
            int border = DWMWA_COLOR_DEFAULT;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));
        }
        catch { }

        try
        {
            var margins = new MARGINS
            {
                cxLeftWidth = -1,
                cxRightWidth = -1,
                cyTopHeight = -1,
                cyBottomHeight = -1
            };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }
        catch { }

        DisableDropShadow(hwnd);
    }

    public static void ShowNoActivate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        SetWindowPos(
            hwnd,
            HWND_TOPMOST,
            0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    public static void HideNoActivate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;
        ShowWindow(hwnd, SW_HIDE);
    }

    const int MaxCopyDataBytes = 1024 * 1024;

    public static string? ReadCopyData(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero)
            return null;
        var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
        if (cds.dwData != (IntPtr)Protocol.CopyDataId || cds.lpData == IntPtr.Zero || cds.cbData <= 0 || cds.cbData > MaxCopyDataBytes)
            return null;
        int chars = cds.cbData / 2;
        return Marshal.PtrToStringUni(cds.lpData, chars);
    }
}
