using System.Runtime.InteropServices;

namespace AxionBox.Core.Rgb;

public sealed partial class RgbAmbientService
{
    private sealed class ShutdownAndPowerState
    {
        public volatile bool SessionLocked;
        public volatile bool DisplayOff;
        public bool IsPaused => SessionLocked || DisplayOff;
    }

    private static void StartShutdownWatcher(CancellationTokenSource cts, ShutdownAndPowerState state)
    {
        var thread = new Thread(() =>
        {
            const uint wmQueryEndSession = 0x0011;
            const uint wmEndSession = 0x0016;
            const uint wmPowerBroadcast = 0x0218;
            const uint wmWtsSessionChange = 0x02B1;
            const int pbtPowerSettingChange = 0x8013;
            const int wtsSessionLock = 0x7;
            const int wtsSessionUnlock = 0x8;
            const int notifyForThisSession = 0;
            const uint wsExToolWindow = 0x00000080;
            Guid guidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

            WndProcDelegate proc = (hwnd, msg, wParam, lParam) =>
            {
                if (msg is wmQueryEndSession or wmEndSession)
                {
                    cts.Cancel();
                }
                else if (msg == wmWtsSessionChange)
                {
                    int code = wParam.ToInt32();
                    if (code == wtsSessionLock) state.SessionLocked = true;
                    else if (code == wtsSessionUnlock) state.SessionLocked = false;
                }
                else if (msg == wmPowerBroadcast && wParam.ToInt32() == pbtPowerSettingChange && lParam != IntPtr.Zero)
                {
                    try
                    {
                        var setting = Marshal.PtrToStructure<PowerBroadcastSetting>(lParam);
                        if (setting.PowerSetting == guidConsoleDisplayState && setting.DataLength >= 4)
                        {
                            int displayState = Marshal.ReadInt32(lParam, Marshal.SizeOf<PowerBroadcastSetting>());
                            state.DisplayOff = displayState == 0;
                        }
                    }
                    catch { }
                }
                return DefWindowProcW(hwnd, msg, wParam, lParam);
            };
            string clsName = $"AxionBoxRgbShutdown-{Environment.ProcessId}";
            var wc = new WndClassW
            {
                LpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
                LpszClassName = clsName
            };
            RegisterClassW(ref wc);
            IntPtr hwnd = CreateWindowExW(wsExToolWindow, clsName, "", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) return;

            bool wtsOk = false;
            IntPtr powerNotify = IntPtr.Zero;
            try
            {
                wtsOk = WTSRegisterSessionNotification(hwnd, notifyForThisSession);
                powerNotify = RegisterPowerSettingNotification(hwnd, ref guidConsoleDisplayState, 0);
                while (!cts.IsCancellationRequested && GetMessageW(out Msg msg, hwnd, 0, 0) > 0)
                {
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            finally
            {
                if (powerNotify != IntPtr.Zero)
                {
                    try { UnregisterPowerSettingNotification(powerNotify); } catch { }
                }
                if (wtsOk)
                {
                    try { WTSUnRegisterSessionNotification(hwnd); } catch { }
                }
                DestroyWindow(hwnd);
                GC.KeepAlive(proc);
            }
        })
        {
            IsBackground = true,
            Name = "RgbShutdownWatcher"
        };
        thread.Start();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassW
    {
        public uint Style;
        public IntPtr LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public IntPtr HInstance;
        public IntPtr HIcon;
        public IntPtr HCursor;
        public IntPtr HbrBackground;
        public string? LpszMenuName;
        public string LpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WndClassW lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Msg lpMsg, IntPtr hwnd, uint msgFilterMin, uint msgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Msg lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Msg lpMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(IntPtr hWnd, int dwFlags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
}
