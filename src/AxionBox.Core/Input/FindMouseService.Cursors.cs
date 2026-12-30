using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace AxionBox.Core.Input;

public sealed partial class FindMouseService
{
    private void TriggerEnlarge(IntPtr hwnd)
    {
        _animTarget = ScaleSteps;
        SetTimer(hwnd, new UIntPtr(AnimTimerId), 16, IntPtr.Zero);
        SetTimer(hwnd, new UIntPtr(RestoreTimerId), RestoreDelayMs, IntPtr.Zero);
    }

    private void StepAnimation(IntPtr hwnd)
    {
        if (_animStep < _animTarget) _animStep++;
        else if (_animStep > _animTarget) _animStep--;

        if (_animStep <= 0)
        {
            KillTimer(hwnd, new UIntPtr(AnimTimerId));
            RestoreAllCursors();
            return;
        }

        ApplyScaledSize(StepPixelSize(_animStep));
        if (_animStep == _animTarget)
            KillTimer(hwnd, new UIntPtr(AnimTimerId));
    }

    private static int StepPixelSize(int step)
    {
        uint dpi = GetCursorMonitorDpi();
        int rest = Math.Max(32, GetSystemMetricsForDpi(13 /* SM_CXCURSOR */, dpi));
        int max = Math.Clamp((int)Math.Round(rest * 2.4), 128, 224);
        double t = Math.Clamp((double)step / ScaleSteps, 0.0, 1.0);
        double eased = 1.0 - (1.0 - t) * (1.0 - t);
        int px = rest + (int)Math.Round((max - rest) * eased);
        return (px + 2) & ~3;
    }

    private static uint GetCursorMonitorDpi()
    {
        if (GetCursorPos(out POINT pt))
        {
            IntPtr mon = MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (mon != IntPtr.Zero && GetDpiForMonitor(mon, 0, out uint dpiX, out _) == 0 && dpiX >= 96)
                return dpiX;
        }
        return 96;
    }

    private void ApplyScaledSize(int size)
    {
        string arrowPath = GetCursorRegPath("Arrow");
        bool arrowOk = ApplyOneCursor(arrowPath, CursorIds[0], size);
        for (int i = 1; i < CursorIds.Length; i++)
        {
            string p = GetCursorRegPath(CursorNames[i]);
            ApplyOneCursor(string.IsNullOrEmpty(p) ? arrowPath : p, CursorIds[i], size);
        }
        for (int i = 0; i < ArrowFallbackIds.Length; i++)
            ApplyOneCursor(arrowPath, ArrowFallbackIds[i], size);

        if (arrowOk) _enlarged = true;
    }

    private bool ApplyOneCursor(string path, uint cursorId, int size)
    {
        IntPtr copy = GetCachedCursorCopy(path, cursorId, size);
        if (copy == IntPtr.Zero) return false;
        if (!SetSystemCursor(copy, cursorId))
        {
            DestroyCursor(copy);
            return false;
        }
        return true;
    }

    private IntPtr GetCachedCursorCopy(string path, uint fallbackOcrId, int size)
    {
        bool hasFile = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        long mtime = hasFile ? File.GetLastWriteTimeUtc(path).Ticks : 0;
        string key = hasFile ? $"{path}|{size}" : $"#builtin:{fallbackOcrId}|{size}";

        if (_cursorCache.TryGetValue(key, out var cached) && cached.Mtime == mtime && cached.Handle != IntPtr.Zero)
        {
            IntPtr dup = CopyIcon(cached.Handle);
            if (dup != IntPtr.Zero) return dup;
        }

        IntPtr loaded = hasFile
            ? LoadImageW(IntPtr.Zero, path, IMAGE_CURSOR, size, size, LR_LOADFROMFILE)
            : LoadImageById(IntPtr.Zero, new IntPtr(fallbackOcrId), IMAGE_CURSOR, size, size, LR_SHARED);

        if (loaded == IntPtr.Zero) return IntPtr.Zero;
        IntPtr copy = CopyIcon(loaded);
        if (hasFile && copy != IntPtr.Zero)
        {
            if (_cursorCache.TryGetValue(key, out var old) && old.Handle != IntPtr.Zero && old.Handle != loaded)
                DestroyCursor(old.Handle);
            _cursorCache[key] = (mtime, loaded);
        }
        return copy != IntPtr.Zero ? copy : loaded;
    }

    private void RestoreAllCursors()
    {
        SystemParametersInfoW(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
        _enlarged = false;
        _animStep = 0;
        _animTarget = 0;
    }

    private void ClearCursorCache()
    {
        foreach (var entry in _cursorCache.Values)
        {
            if (entry.Handle != IntPtr.Zero) DestroyCursor(entry.Handle);
        }
        _cursorCache.Clear();
    }

    private static string GetCursorRegPath(string name)
    {
        try
        {
            object? val = Registry.GetValue(@"HKEY_CURRENT_USER\Control Panel\Cursors", name, "");
            string raw = Convert.ToString(val) ?? "";
            return string.IsNullOrWhiteSpace(raw) ? "" : Environment.ExpandEnvironmentVariables(raw);
        }
        catch { return ""; }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage, usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType, dwSize;
        public IntPtr hDevice, wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWMOUSE
    {
        public ushort usFlags;
        public uint ulButtons;
        public uint ulRawButtons;
        public int lLastX, lLastY;
        public uint ulExtraInformation;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? lpModuleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint elapseMs, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, UIntPtr id);
    [DllImport("user32.dll")] private static extern bool RegisterRawInputDevices(ref RAWINPUTDEVICE pRawInputDevices, uint uiNumDevices, uint cbSize);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr hRawInput, uint uiCommand, IntPtr pData, ref uint pcbSize, uint cbSizeHeader);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll", EntryPoint = "LoadImageW")] private static extern IntPtr LoadImageById(IntPtr hInst, IntPtr id, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll")] private static extern IntPtr CopyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern bool DestroyCursor(IntPtr hCursor);
    [DllImport("user32.dll")] private static extern bool SetSystemCursor(IntPtr hcur, uint id);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);
}
