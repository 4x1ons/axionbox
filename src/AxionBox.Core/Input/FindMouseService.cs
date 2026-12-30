using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using AxionBox.Core.Config;

namespace AxionBox.Core.Input;

/// <summary>
/// Zero-wakeup Find-Mouse cursor scaler hostable directly inside `ImeHudWinUi` (saving 1 CLR process / ~30MB WS)
/// or runnable standalone. Uses `WaitForConnectionAsync(CancellationToken)` for zero idle CPU wakeups.
/// </summary>
public sealed partial class FindMouseService : IDisposable
{
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_INPUT = 0x00FF;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_APP = 0x8000;
    private const uint WM_APP_PAUSE = WM_APP + 1;
    private const uint WM_APP_RESUME = WM_APP + 2;
    private const uint WM_APP_LARGE = WM_APP + 3;
    private const uint WM_APP_REST = WM_APP + 4;
    private const uint WM_APP_STOP = WM_APP + 5;

    private const int ScaleSteps = 8;
    private const uint AnimTimerId = 1;
    private const uint RestoreTimerId = 2;
    private const int RestoreDelayMs = 1400;

    private const uint SPI_SETCURSORS = 0x0057;
    private const uint IMAGE_CURSOR = 2;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint LR_SHARED = 0x8000;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDEV_INPUTSINK = 0x00000100;

    private static readonly uint[] CursorIds = [32512, 32513, 32514, 32515, 32516, 32649];
    private static readonly string[] CursorNames = ["Arrow", "IBeam", "Wait", "Crosshair", "UpArrow", "Hand"];
    private static readonly uint[] ArrowFallbackIds = [32642, 32643, 32644, 32645, 32646, 32648, 32650];

    private readonly FindMouseShakeDetector _detector = new();
    private readonly Dictionary<string, (long Mtime, IntPtr Handle)> _cursorCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stopCts = new();
    private readonly ManualResetEventSlim _hwndReady = new(false);
    private readonly bool _hostedInHud;
    private readonly string _pipeName;

    private Mutex? _instanceMutex;
    private Thread? _staThread;
    private Thread? _pipeThread;
    private IntPtr _rawHwnd;
    private volatile bool _paused;
    private volatile bool _enlarged;
    private int _animStep;
    private int _animTarget;
    private WndProcDelegate? _wndProcPin;
    private bool _disposed;

    public bool IsActive { get; }

    public static string ComputeAhkPipeName(string repoRoot)
    {
        string normalized = Path.GetFullPath(repoRoot).TrimEnd('\\', '/').ToLowerInvariant();
        byte[] utf8 = Encoding.UTF8.GetBytes(normalized);
        uint hash = 2166136261u;
        foreach (byte b in utf8)
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return $"AxionBox-FindMouse-{hash:x8}";
    }

    public FindMouseService(string repoRoot, bool hostedInHud = true, string? pipeNameOverride = null)
    {
        _hostedInHud = hostedInHud;
        string canonical = RepoLocator.CanonicalizePath(repoRoot);
        string repoHash = RepoLocator.ComputeRepoHashHex(canonical, 16);
        _pipeName = string.IsNullOrWhiteSpace(pipeNameOverride) ? ComputeAhkPipeName(canonical) : pipeNameOverride;
        bool findMouseEnabled = true;
        try
        {
            var (values, _) = ControlsStore.ReadSnapshot(canonical);
            if (values.TryGetValue("feature_FindMouse_enabled", out object? val) && val is bool b)
                findMouseEnabled = b;
        }
        catch { }
        _paused = !findMouseEnabled;

        string mutexName = $"Local\\AxionBox-FindMouseHost-{repoHash}";
        var mutex = new Mutex(true, mutexName, out bool created);
        if (!created && hostedInHud)
        {
            mutex.Dispose();
            TryStopStandalonePipe(_pipeName);
            for (int attempt = 0; attempt < 12; attempt++)
            {
                Thread.Sleep(100);
                var retry = new Mutex(true, mutexName, out created);
                if (created)
                {
                    mutex = retry;
                    break;
                }
                retry.Dispose();
            }
        }
        if (!created)
        {
            if (!_hostedInHud) mutex.Dispose();
            IsActive = false;
            return;
        }

        _instanceMutex = mutex;
        IsActive = true;

        _staThread = new Thread(RunRawInputActorLoop)
        {
            IsBackground = true,
            Name = "FindMouseActor"
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();

        _pipeThread = new Thread(ServeNamedPipe)
        {
            IsBackground = true,
            Name = "FindMousePipe"
        };
        _pipeThread.Start();
    }

    private static void TryStopStandalonePipe(string pipeName)
    {
        try
        {
            string status;
            using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
            {
                client.Connect(300);
                byte[] cmd = Encoding.UTF8.GetBytes("status\n");
                client.Write(cmd, 0, cmd.Length);
                client.Flush();
                byte[] buf = new byte[256];
                int n = client.Read(buf, 0, buf.Length);
                status = n > 0 ? Encoding.UTF8.GetString(buf, 0, n) : "";
            }
            if (status.Contains("hosted=1", StringComparison.OrdinalIgnoreCase))
                return;

            using var stopClient = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut);
            stopClient.Connect(300);
            byte[] stopCmd = Encoding.UTF8.GetBytes("stop\n");
            stopClient.Write(stopCmd, 0, stopCmd.Length);
            stopClient.Flush();
        }
        catch { }
    }

    private void ServeNamedPipe()
    {
        var security = new PipeSecurity();
        var userSid = WindowsIdentity.GetCurrent().User;
        if (userSid != null)
            security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));

        while (!_stopCts.IsCancellationRequested)
        {
            try
            {
                using var server = NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 512,
                    outBufferSize: 512,
                    security);

                server.WaitForConnectionAsync(_stopCts.Token).GetAwaiter().GetResult();

                byte[] buf = new byte[256];
                int read;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token))
                {
                    readCts.CancelAfter(1000);
                    read = server.ReadAsync(buf, 0, buf.Length, readCts.Token).GetAwaiter().GetResult();
                }
                if (read <= 0) continue;
                string cmd = Encoding.UTF8.GetString(buf, 0, read).Trim().Split('\n')[0].Trim().ToLowerInvariant();
                string reply = HandleControlCommand(cmd);
                byte[] outBytes = Encoding.UTF8.GetBytes(reply + "\n");
                server.Write(outBytes, 0, outBytes.Length);
                server.Flush();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (_stopCts.IsCancellationRequested) break;
                try { _stopCts.Token.WaitHandle.WaitOne(50); } catch { break; }
            }
        }
    }

    private string HandleControlCommand(string cmd) =>
        cmd switch
        {
            "ping" => "ok",
            "pause" => PostActorMessage(WM_APP_PAUSE) ? "ok" : "err",
            "resume" => PostActorMessage(WM_APP_RESUME) ? "ok" : "err",
            "large" => PostActorMessage(WM_APP_LARGE) ? "ok" : "err",
            "rest" => PostActorMessage(WM_APP_REST) ? "ok" : "err",
            "stop" => PostActorMessage(_hostedInHud ? WM_APP_PAUSE : WM_APP_STOP) ? "ok" : "err",
            "status" => $"ok|hosted={(_hostedInHud ? 1 : 0)}|paused={(_paused ? 1 : 0)}|enlarged={(_enlarged ? 1 : 0)}|triggers={_detector.Triggers}",
            _ => "unknown"
        };

    private bool PostActorMessage(uint msg)
    {
        IntPtr hwnd = Volatile.Read(ref _rawHwnd);
        return hwnd != IntPtr.Zero && PostMessageW(hwnd, msg, IntPtr.Zero, IntPtr.Zero);
    }

    private void RunRawInputActorLoop()
    {
        try
        {
            _wndProcPin = RawWndProc;
            IntPtr hInstance = GetModuleHandleW(null);
            string className = $"AxionBoxFindMouseHosted_{Environment.ProcessId}_{Environment.CurrentManagedThreadId}";

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_wndProcPin),
                hInstance = hInstance,
                lpszClassName = className
            };
            RegisterClassExW(ref wc);

            IntPtr hwnd = CreateWindowExW(0, className, className, 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, hInstance, IntPtr.Zero);
            Volatile.Write(ref _rawHwnd, hwnd);
            _hwndReady.Set();
            if (hwnd == IntPtr.Zero || _stopCts.IsCancellationRequested)
            {
                if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
                Volatile.Write(ref _rawHwnd, IntPtr.Zero);
                return;
            }

            var rid = new RAWINPUTDEVICE
            {
                usUsagePage = 0x01,
                usUsage = 0x02,
                dwFlags = RIDEV_INPUTSINK,
                hwndTarget = hwnd
            };
            RegisterRawInputDevices(ref rid, 1, (uint)System.Runtime.InteropServices.Marshal.SizeOf<RAWINPUTDEVICE>());

            while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        finally
        {
            Volatile.Write(ref _rawHwnd, IntPtr.Zero);
            _hwndReady.Set();
            if (_enlarged) RestoreAllCursors();
            ClearCursorCache();
        }
    }

    private IntPtr RawWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_INPUT:
                if (!_paused) HandleRawMouseInput(lParam);
                return IntPtr.Zero;

            case WM_TIMER:
                uint id = (uint)wParam.ToInt64();
                if (id == AnimTimerId) StepAnimation(hwnd);
                else if (id == RestoreTimerId)
                {
                    KillTimer(hwnd, new UIntPtr(RestoreTimerId));
                    _animTarget = 0;
                    SetTimer(hwnd, new UIntPtr(AnimTimerId), 16, IntPtr.Zero);
                }
                return IntPtr.Zero;

            case WM_APP_PAUSE:
                _paused = true;
                _detector.Reset();
                if (_enlarged) RestoreAllCursors();
                return IntPtr.Zero;

            case WM_APP_RESUME:
                _paused = false;
                _detector.Reset();
                return IntPtr.Zero;

            case WM_APP_LARGE:
                TriggerEnlarge(hwnd);
                return IntPtr.Zero;

            case WM_APP_REST:
                KillTimer(hwnd, new UIntPtr(AnimTimerId));
                KillTimer(hwnd, new UIntPtr(RestoreTimerId));
                RestoreAllCursors();
                return IntPtr.Zero;

            case WM_APP_STOP:
                PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                return IntPtr.Zero;

            case WM_CLOSE:
                DestroyWindow(hwnd);
                return IntPtr.Zero;

            case WM_DESTROY:
                KillTimer(hwnd, new UIntPtr(AnimTimerId));
                KillTimer(hwnd, new UIntPtr(RestoreTimerId));
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void HandleRawMouseInput(IntPtr hRawInput)
    {
        uint size = 0;
        if (GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, (uint)System.Runtime.InteropServices.Marshal.SizeOf<RAWINPUTHEADER>()) != 0 || size == 0 || size > 4096)
            return;

        IntPtr buf = System.Runtime.InteropServices.Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(hRawInput, RID_INPUT, buf, ref size, (uint)System.Runtime.InteropServices.Marshal.SizeOf<RAWINPUTHEADER>()) != size)
                return;

            var header = System.Runtime.InteropServices.Marshal.PtrToStructure<RAWINPUTHEADER>(buf);
            if (header.dwType != 0 /* RIM_TYPEMOUSE */) return;

            var mouse = System.Runtime.InteropServices.Marshal.PtrToStructure<RAWMOUSE>(IntPtr.Add(buf, System.Runtime.InteropServices.Marshal.SizeOf<RAWINPUTHEADER>()));
            if ((mouse.usFlags & 0x01 /* MOUSE_MOVE_ABSOLUTE */) != 0) return;

            bool buttonDown = (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;
            uint dpi = GetCursorMonitorDpi();
            double scale = Math.Max(1.0, dpi / 96.0);
            double dx = mouse.lLastX / scale;
            double dy = mouse.lLastY / scale;

            if (_detector.ObserveDelta(dx, dy, Environment.TickCount64, buttonDown, _enlarged))
                TriggerEnlarge(_rawHwnd);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buf);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopCts.Cancel();
        if (_staThread != null)
        {
            _hwndReady.Wait(TimeSpan.FromMilliseconds(500));
            PostActorMessage(WM_APP_STOP);
            try { _staThread.Join(1500); } catch { }
        }
        try { _pipeThread?.Join(500); } catch { }
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        _instanceMutex = null;
        _hwndReady.Dispose();
        _stopCts.Dispose();
    }
}
