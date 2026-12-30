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

/// <summary>
/// 原生 HWND 宿主。32×32 DIP 方芯片，跟 caret，点穿，不抢焦点。
/// WinUI 只通过 DesktopWindowXamlSource 画 CN / EN / CAPS 三套 stroke 图标。
/// 正式生命周期：创建一次 → Hide → ShowNoActivate → Hide → 复用，不销毁 Island。
/// Island SystemBackdrop 必须等消息循环至少一个 tick 后再设。
/// 90ms 淡入、110ms 淡出；连续 STATE 用 generation 挡住旧的淡出 Completed。
/// </summary>
internal sealed partial class HudHost : IDisposable
{
    const string ClassName = Protocol.WindowClass;
    const string WindowTitle = Protocol.WindowTitle;
    const uint QuitTimerId = 1;
    const uint BackdropTimerId = 3;
    const uint HideTimerId = 4;
    const double WidthDip = 32;
    const double HeightDip = 32;
    const double AnchorGapDip = 7;
    const int ShowAnimMs = 90;
    const int HideAnimMs = 110;

    static readonly string[] RotateStates = ["CN", "EN", "CAPS"];

    readonly Native.WndProc _wndProc;
    readonly GCHandle _wndProcPin;
    readonly DispatcherQueue _dispatcher;
    readonly IntPtr _hwnd;
    readonly DesktopWindowXamlSource _xamlSource;
    readonly HudContent _content;
    readonly UISettings _uiSettings;
    readonly DispatcherQueueTimer _cycleTimer;
    readonly HashSet<long> _islandSiteLogged = [];

    TranslationPanelHost? _panel;
    AxionBoxSettingsWindow? _settings;
    AxionBoxTray? _tray;
    CaretTrackerService? _caretTracker;
    ThemeHostedService? _themeHosted;
    SceneAutoSwitchService? _sceneAutoSwitch;
    AxionBox.Core.Input.FindMouseService? _findMouse;
    AxionBox.Core.Ops.AxionBoxRpcServer? _rpcServer;
    IslandSystemBackdrop? _islandBackdrop;
    Storyboard? _showStoryboard;
    Storyboard? _hideStoryboard;
    IntPtr _foregroundBeforeShow;
    IntPtr _cycleForeground;
    int _cycleIndex;
    int _cycleRounds;
    int _cycleChanged;
    int _cycleStolen;
    int _showGeneration;
    bool _visible;
    bool _hiding;
    bool _backdropApplied;
    bool _closing;
    bool _disposed;

    public IntPtr Handle => _hwnd;
    public bool CycleFailed { get; private set; }

    /// <summary>
    /// Island 自己画材质、并且系统透明效果开着时，宿主必须 DWMSBT_NONE。
    /// 透明关了就退回宿主 Transient，让 DWM 自己降成实色。
    /// 高对比度只读、不测、不改系统设置。
    /// </summary>
    bool ShouldApplyIslandBackdrop =>
        Native.TransparencyEnabled() && !Native.HighContrastEnabled();

    int HostBackdrop =>
        ShouldApplyIslandBackdrop
            ? Native.DWMSBT_NONE
            : Native.DWMSBT_TRANSIENTWINDOW;

    public HudHost(bool enableTray = true)
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("当前线程没有 DispatcherQueue");
        _wndProc = WndProc;
        // 委托必须钉住，否则 GC 后窗口过程会变成野指针。
        _wndProcPin = GCHandle.Alloc(_wndProc);

        RegisterClass();
        HudLog.Line("class-ok");
        _hwnd = CreatePopup();
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("CreateWindowExW 失败: " + Marshal.GetLastWin32Error());
        HudLog.Line("create-hwnd=" + _hwnd.ToInt64());
        // Allow Medium-IL callers (Raycast axionbox-settings.ps1 / non-elevated AHK) to deliver WM_COPYDATA
        // even if the resident HUD was launched from an elevated terminal.
        bool uipiAllowed = Native.ChangeWindowMessageFilterEx(_hwnd, Native.WM_COPYDATA, Native.MSGFLT_ALLOW, IntPtr.Zero);
        HudLog.Line("uipi-copydata-allow=" + uipiAllowed);

        ApplyHostChrome();
        HudLog.Line("dwm-ok dark=" + Native.AppsUseDarkMode()
            + " transparency=" + Native.TransparencyEnabled()
            + " high-contrast=" + Native.HighContrastEnabled()
            + " host-backdrop=" + HostBackdrop
            + " island-backdrop=" + ShouldApplyIslandBackdrop);

        _xamlSource = new DesktopWindowXamlSource();
        HudLog.Line("xaml-source-ctor-ok");
        _xamlSource.Initialize(Win32Interop.GetWindowIdFromWindow(_hwnd));
        HudLog.Line("xaml-source-init-ok");
        // Application.Resources 这时才可用，ThemeResource 才能解析。
        HudApp.TryEnsureControlsResources("after-island");

        _content = new HudContent();
        _content.SetRequestedTheme(Native.AppsUseDarkMode());
        _content.Root.Opacity = 0;
        _xamlSource.Content = _content.Root;
        HudLog.Line("content-ok");
        ResizeIsland();
        HudLog.Line("island-resize-ok");

        _uiSettings = new UISettings();
        _uiSettings.ColorValuesChanged += OnColorValuesChanged;

        _cycleTimer = _dispatcher.CreateTimer();
        _cycleTimer.IsRepeating = true;
        // 4ms 一轮 tick，给 Island layout / DWM 一点时间，200 轮大约 1.6s。
        _cycleTimer.Interval = TimeSpan.FromMilliseconds(4);
        _cycleTimer.Tick += OnCycleTick;

        // 启动后默认隐藏，等 ShowState / 循环测试再 ShowNoActivate。
        Native.HideNoActivate(_hwnd);
        HudLog.Line("host-hidden dpi=" + Native.GetDpiForWindow(_hwnd));

        // 不要在 Initialize / Content 赋值附近同步设 SystemBackdrop。
        _content.Root.Loaded += OnContentLoadedForBackdrop;
        if (enableTray)
        {
            try { _tray = new AxionBoxTray(_hwnd, ShowSettings, _dispatcher); }
            catch (Exception error) { HudLog.Line("toolbox-tray=init-failed kind=" + error.GetType().Name); }
            try { _caretTracker = new CaretTrackerService(); }
            catch (Exception error) { HudLog.Line("caret-tracker=init-failed kind=" + error.GetType().Name); }
            try { _themeHosted = new ThemeHostedService(_hwnd); }
            catch (Exception error) { HudLog.Line("theme-hosted=init-failed kind=" + error.GetType().Name); }
            string? repo = AxionBox.Core.Config.RepoLocator.FindRepositoryRoot();
            if (repo != null)
            {
                try { _sceneAutoSwitch = new SceneAutoSwitchService(repo); }
                catch (Exception error) { HudLog.Line("scene-auto=init-failed kind=" + error.GetType().Name); }
                try
                {
                    _findMouse = new AxionBox.Core.Input.FindMouseService(repo, hostedInHud: true);
                    HudLog.Line("find-mouse-hosted active=" + _findMouse.IsActive);
                }
                catch (Exception error) { HudLog.Line("find-mouse=init-failed kind=" + error.GetType().Name); }
                try
                {
                    _rpcServer = new AxionBox.Core.Ops.AxionBoxRpcServer(
                        repo,
                        onThemeReload: _ => _themeHosted != null ? _themeHosted.ReloadScheduleNowAsync() : Task.FromResult(false));
                }
                catch (Exception error) { HudLog.Line("rpc-server=init-failed kind=" + error.GetType().Name); }
            }
            ScheduleWorkingSetTrim("startup", TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>
    /// 翻译面板按需创建。--cycle / 纯 IME 芯片路径不要提前占第二扇 HWND。
    /// </summary>
    TranslationPanelHost Panel
    {
        get
        {
            if (_panel == null)
            {
                _panel = new TranslationPanelHost();
                _panel.SettingsRequested += (_, _) => ShowSettings();
                HudLog.Line("translation-host-ok hwnd=" + _panel.Handle.ToInt64());
            }
            return _panel;
        }
    }

    void ShowSettings()
    {
        if (_closing) return;
        if (_settings == null)
        {
            _settings = new AxionBoxSettingsWindow(() => { if (_tray != null) _ = _tray.RefreshPreferencesAsync(force: true); });
            _settings.Closed += (_, _) =>
            {
                _settings = null;
                ScheduleWorkingSetTrim("settings-closed", TimeSpan.FromSeconds(3));
            };
        }
        _settings.Activate();
        HudLog.Line("settings-open");
    }

    /// <summary>
    /// 跟随光标：只搬窗口位置，不改状态、不改时长、不动淡入淡出。
    /// 没有淡入淡出，所以不会闪。
    /// </summary>
    void MoveTo(Protocol.Message message)
    {
        if (!_visible || _hiding || _closing)
            return;
        bool real = Protocol.IsRealCaretSource(message.AnchorSource);
        PlaceAtCaret(message.X, message.Y, message.Dpi, message.TargetHwnd, log: false);
        if (real)
            HudLog.Line("move source=" + message.AnchorSource
                + " x=" + message.X + " y=" + message.Y);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (!_closing && _hwnd != IntPtr.Zero)
            try { CloseHud("dispose"); } catch { }
        try { _rpcServer?.Dispose(); } catch { }
        _rpcServer = null;
        try { _findMouse?.Dispose(); } catch { }
        _findMouse = null;
        try { _sceneAutoSwitch?.Dispose(); } catch { }
        _sceneAutoSwitch = null;
        try { _themeHosted?.Dispose(); } catch { }
        try { _caretTracker?.Dispose(); } catch { }
        try { _tray?.Dispose(); } catch { }
        try { _uiSettings.ColorValuesChanged -= OnColorValuesChanged; } catch { }
        try { _cycleTimer.Tick -= OnCycleTick; } catch { }
        // CloseHud 已经 DetachIsland。这里只 unpin，避免二次 Dispose Island。
        if (_wndProcPin.IsAllocated)
            _wndProcPin.Free();
        HudLog.Line("host-disposed");
    }

    void ScheduleWorkingSetTrim(string reason, TimeSpan delay)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay);
                if (_disposed || _closing || _settings != null || _visible)
                    return;
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                EmptyWorkingSet(System.Diagnostics.Process.GetCurrentProcess().Handle);
                HudLog.Line("ws-trimmed reason=" + reason);
            }
            catch { }
        });
    }

    [DllImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool EmptyWorkingSet(IntPtr hProcess);

    void OnContentLoadedForBackdrop(object sender, RoutedEventArgs e)
    {
        _content.Root.Loaded -= OnContentLoadedForBackdrop;
        if (!ShouldApplyIslandBackdrop)
        {
            HudLog.Line("island-backdrop=skip"
                + " transparency=" + Native.TransparencyEnabled()
                + " high-contrast=" + Native.HighContrastEnabled());
            TryIslandSiteChrome();
            return;
        }

        HudLog.Line("island-backdrop-schedule kind=Acrylic.Default");
        // 再入队一次：Loaded 已经发生，这条 callback 会在当前消息循环的下一个 tick 跑。
        bool queued = _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, ApplyIslandBackdrop);
        HudLog.Line("island-backdrop-enqueued=" + queued);
    }

    void ApplyIslandBackdrop()
    {
        if (_backdropApplied || _closing || _disposed)
            return;
        if (!ShouldApplyIslandBackdrop)
        {
            HudLog.Line("island-backdrop-apply-skip transparency=" + Native.TransparencyEnabled()
                + " high-contrast=" + Native.HighContrastEnabled());
            ApplyHostChrome();
            return;
        }
        _backdropApplied = true;

        HudLog.Line("island-backdrop-begin=Acrylic"
            + " supported=" + IslandSystemBackdrop.IsSupported()
            + " high-contrast=" + Native.HighContrastEnabled());
        try
        {
            if (!IslandSystemBackdrop.IsSupported())
            {
                HudLog.Line("island-backdrop-skip-unsupported");
                _backdropApplied = false;
                ApplyHostChrome();
                return;
            }

            // Composition Controller，强制 IsInputActive。不要用默认 DesktopAcrylicBackdrop。
            _islandBackdrop = new IslandSystemBackdrop();
            _xamlSource.SystemBackdrop = _islandBackdrop;
            _islandBackdrop.ForceInputActive();
            _islandBackdrop.SyncTheme(Native.AppsUseDarkMode());
            HudLog.Line("island-backdrop-ok=" + _islandBackdrop.GetType().Name
                + " kind=Acrylic"
                + " current=" + (_xamlSource.SystemBackdrop?.GetType().Name ?? "null"));
            TryIslandSiteChrome();
            // OnTargetConnected 可能还没跑完，下一个 tick 再钉一次激活态。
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
            HudLog.Line("island-backdrop-failed=" + ex);
            _islandBackdrop = null;
            _backdropApplied = false;
        }
    }

    void OnCycleTick(DispatcherQueueTimer sender, object args)
    {
        if (_closing)
        {
            _cycleTimer.Stop();
            return;
        }

        // 一轮 = show + hide。tick 偶数 show，奇数 hide。
        if (_cycleIndex >= _cycleRounds * 2)
        {
            _cycleTimer.Stop();
            FinishCycle();
            return;
        }

        if (_cycleIndex % 2 == 0)
        {
            string state = RotateStates[(_cycleIndex / 2) % RotateStates.Length];
            ShowState(state, logFocus: _cycleIndex == 0, animate: false);
        }
        else
        {
            HideNoActivate(animate: false);
        }

        IntPtr fg = Native.GetForegroundWindow();
        if (fg == _hwnd)
        {
            _cycleStolen++;
            if (_cycleStolen <= 8)
                HudLog.Line("stole i=" + _cycleIndex + " fg=" + fg.ToInt64());
        }
        else if (fg != _cycleForeground)
        {
            _cycleChanged++;
            if (_cycleChanged <= 8)
                HudLog.Line("fg-changed i=" + _cycleIndex + " fg=" + fg.ToInt64());
            _cycleForeground = fg;
        }

        _cycleIndex++;
    }

    void FinishCycle()
    {
        CycleFailed = _cycleStolen != 0;
        HudLog.Line("cycle-done shown=" + _cycleRounds
            + " stolen=" + _cycleStolen
            + " fg-changed=" + _cycleChanged);
        HudLog.Line("stole-focus=" + CycleFailed);
        HudLog.Line(CycleFailed ? "pass=0" : "pass=1");
        CloseHud(CycleFailed ? "cycle-focus" : "cycle-ok");
    }

    void OnColorValuesChanged(UISettings sender, object args)
    {
        // UISettings 回调不在 UI 线程，必须跳回 Dispatcher。
        _dispatcher.TryEnqueue(() => SyncThemeFromSystem("ColorValuesChanged"));
    }

    void SyncThemeFromSystem(string reason)
    {
        if (_closing || _disposed)
            return;

        bool dark = Native.AppsUseDarkMode();
        bool transparency = Native.TransparencyEnabled();
        HudLog.Line("theme-sync reason=" + reason
            + " dark=" + dark
            + " transparency=" + transparency
            + " high-contrast=" + Native.HighContrastEnabled()
            + " island=" + ShouldApplyIslandBackdrop);
        _content.SetRequestedTheme(dark);
        _islandBackdrop?.SyncTheme(dark);
        SyncIslandBackdropWithTransparency();
        ApplyHostChrome(dark);
        ResizeIsland();
        _panel?.SyncThemeFromSystem(reason);
        _tray?.SyncTheme();
        _settings?.SyncTitleTheme();
    }

    void ApplyHostChrome(bool? dark = null)
    {
        Native.ApplyDwmChrome(_hwnd, dark, HostBackdrop);
        TryIslandSiteChrome(dark);
    }

    /// <summary>
    /// 可选尝试：给 Island 子 HWND 再打一次 DWM chrome。
    /// 实测站点 corner 读回 0，真正裁圆的是宿主 ROUNDSMALL。打不上不算失败。
    /// 不要 SetWindowRgn。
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
            HudLog.Line("host-chrome hwnd=" + _hwnd.ToInt64()
                + " corner=" + hostCorner
                + " expected=" + (highContrast ? "none" : "roundsmall"));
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
            HudLog.Line("island-site-chrome source=" + source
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
            HudLog.Line("island-site-bridge-failed=" + ex.GetType().Name);
        }

        Native.ForEachChildWindow(_hwnd, child => ApplyOne(child, "enum-child"));
    }

    /// <summary>
    /// 透明开且非高对比度：Island 画 Acrylic。否则拆掉 Island 材质，宿主 Transient 自己降成实色。
    /// </summary>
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
            HudLog.Line("island-backdrop-cleared transparency=" + Native.TransparencyEnabled()
                + " high-contrast=" + Native.HighContrastEnabled());
        }
        catch (Exception ex)
        {
            HudLog.Line("island-backdrop-clear-failed=" + ex.GetType().Name);
        }
        _islandBackdrop = null;
        _backdropApplied = false;
    }
}
