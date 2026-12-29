using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using WinRT.Interop;

namespace AxionBox.ImeHudWinUi;

/// <summary>
/// 翻译面板独立顶层宿主。不能复用 HudHost：芯片是 NOACTIVATE + 点穿，面板要能点、能钉、能输入。
/// HWND 独立，不塞进 32×32 IME 芯片。Acrylic.Default，宿主 DWM ROUNDSMALL，不用 SetWindowRgn，不用 Thin。
/// </summary>
internal sealed partial class TranslationPanelHost : IDisposable
{
    public const string ClassName = "AxionBoxImeHudPanel";
    public const string WindowTitle = "AxionBoxImeHudPanel";
    const uint WorkflowMessage = 0x8000 + 76;
    IntPtr _actionOwner;
    int _actionRequest;
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    static extern bool PostWorkflowMessage(IntPtr hwnd, uint message, IntPtr request, IntPtr action);

    readonly Native.WndProc _wndProc;
    readonly GCHandle _wndProcPin;
    readonly Native.WinEventDelegate _winEventProc;
    readonly GCHandle _winEventPin;
    readonly Native.HookProc _mouseHookProc;
    readonly GCHandle _mouseHookPin;
    readonly DispatcherQueue _dispatcher;
    readonly IntPtr _hwnd;
    readonly DesktopWindowXamlSource _xamlSource;
    readonly TranslationPanel _content;
    readonly UISettings _uiSettings;
    readonly HashSet<long> _islandSiteLogged = [];

    IslandSystemBackdrop? _islandBackdrop;
    TranslationSource.Result _source = TranslationSource.Empty();
    TranslationResult.Result _result = TranslationResult.Empty();
    IntPtr _foregroundHook;
    IntPtr _mouseHook;
    IntPtr _openForeground;
    int _dismissEpoch;
    int _menuOpen;
    bool _visible;
    bool _pinned;
    Native.RECT _pinnedRect;
    bool _hasPinnedRect;
    bool _backdropApplied;
    bool _closing;
    bool _disposed;
    CancellationTokenSource? _aiCts;
    long _aiGeneration;
    readonly List<(string Role, string Content)> _followUpTurns = [];

    public IntPtr Handle => _hwnd;
    public bool IsVisible => _visible;
    public bool IsPinned => _pinned;
    public event EventHandler? SettingsRequested;

    bool ShouldApplyIslandBackdrop =>
        Native.TransparencyEnabled() && !Native.HighContrastEnabled();

    int HostBackdrop =>
        ShouldApplyIslandBackdrop
            ? Native.DWMSBT_NONE
            : Native.DWMSBT_TRANSIENTWINDOW;

    public TranslationPanelHost()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("当前线程没有 DispatcherQueue");
        _wndProc = WndProc;
        _wndProcPin = GCHandle.Alloc(_wndProc);
        // EVENT_SYSTEM_FOREGROUND 回调在钩子线程，委托必须钉住。
        _winEventProc = OnWinEvent;
        _winEventPin = GCHandle.Alloc(_winEventProc);
        // 同一窗口里点别处不换前台。WH_MOUSE_LL 用来抓面板外的按下。
        _mouseHookProc = OnMouseHook;
        _mouseHookPin = GCHandle.Alloc(_mouseHookProc);

        RegisterClass();
        HudLog.Line("translation-class-ok");
        _hwnd = CreatePopup();
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("翻译面板 CreateWindowExW 失败: " + Marshal.GetLastWin32Error());
        HudLog.Line("translation-create-hwnd=" + _hwnd.ToInt64());

        ApplyHostChrome();
        HudLog.Line("translation-dwm-ok dark=" + Native.AppsUseDarkMode()
            + " transparency=" + Native.TransparencyEnabled()
            + " high-contrast=" + Native.HighContrastEnabled()
            + " host-backdrop=" + HostBackdrop
            + " noactivate=False hit-transparent=False");

        _xamlSource = new DesktopWindowXamlSource();
        _xamlSource.Initialize(Win32Interop.GetWindowIdFromWindow(_hwnd));
        HudApp.TryEnsureControlsResources("after-panel-island");

        _content = new TranslationPanel();
        _content.SetRequestedTheme(Native.AppsUseDarkMode());
        _content.PinChanged += OnPinChanged;
        _content.CloseRequested += (_, _) => Hide();
        _content.CopyRequested += (_, target) => Copy(target);
        _content.SpeechRequested += (_, _) => RequestSpeech();
        _content.SettingsRequested += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty);
        _content.WorkflowActionRequested += (_, action) => NotifyAction(action);
        _content.MenuStateChanged += (_, open) => Volatile.Write(ref _menuOpen, open ? 1 : 0);
        _content.DragRequested += (_, _) => BeginCaptionDrag();
        _content.ExportRequested += (_, _) => ExportCurrentMarkdown();
        _content.HistoryEntrySelected += (_, pair) => LoadHistoryPair(pair.Source, pair.Result);
        _content.AiActionRequested += (_, action) => _ = RunAiActionAsync(action);
        _content.FollowUpSubmitted += (_, question) => _ = RunFollowUpAsync(question);
        _content.ResetFollowUpRequested += (_, _) =>
        {
            _followUpTurns.Clear();
            _content.SetFollowUpStatus(0, busy: false);
        };
        _xamlSource.Content = _content.Root;
        ResizeIsland();

        _uiSettings = new UISettings();
        _uiSettings.ColorValuesChanged += OnColorValuesChanged;

        Native.HideNoActivate(_hwnd);
        HudLog.Line("translation-host-hidden dpi=" + Native.GetDpiForWindow(_hwnd));
        RegisterForegroundListener();
        _content.Root.Loaded += OnContentLoadedForBackdrop;
    }

    public void Dispatch(TranslationPanelProtocol.Message message)
    {
        switch (message.Kind)
        {
            case TranslationPanelProtocol.Kind.Open:
                Open(message);
                break;
            case TranslationPanelProtocol.Kind.Move:
                Move(message.X, message.Y, message.Dpi, message.Source);
                break;
            case TranslationPanelProtocol.Kind.Text:
                ApplySource(message.TextSource, message.Payload);
                break;
            case TranslationPanelProtocol.Kind.Result:
                ApplyResult(message.ResultSource, message.Payload);
                break;
            case TranslationPanelProtocol.Kind.Copy:
                Copy(message.CopyTarget);
                break;
            case TranslationPanelProtocol.Kind.Actions:
                if (_visible && Native.IsWindow(new IntPtr(message.ActionOwner)))
                {
                    _actionOwner = new IntPtr(message.ActionOwner);
                    _actionRequest = message.RequestId;
                    _content.SetSpeechState(message.ActionReady, message.Speaking);
                    _content.SetWorkflowState(true, message.Busy, message.Speaking);
                    HudLog.Line("translation-actions request=" + _actionRequest
                        + " ready=" + message.ActionReady + " speaking=" + message.Speaking);
                }
                break;
            case TranslationPanelProtocol.Kind.Progress:
                if (_visible && message.RequestId == _actionRequest)
                    _content.SetProgress(message.Completed, message.Total, message.Failed);
                break;
            case TranslationPanelProtocol.Kind.Speak:
                RequestSpeech();
                break;
            case TranslationPanelProtocol.Kind.Close:
                Hide();
                break;
            case TranslationPanelProtocol.Kind.Pin:
                SetPinned(message.Pin);
                break;
            case TranslationPanelProtocol.Kind.Ping:
                HudLog.Line("translation-ping visible=" + _visible
                    + " pinned=" + _pinned
                    + " hwnd=" + _hwnd.ToInt64());
                break;
        }
    }

    public void SyncThemeFromSystem(string reason)
    {
        if (_closing || _disposed)
            return;

        bool dark = Native.AppsUseDarkMode();
        HudLog.Line("translation-theme-sync reason=" + reason
            + " dark=" + dark
            + " transparency=" + Native.TransparencyEnabled()
            + " high-contrast=" + Native.HighContrastEnabled());
        _content.SetRequestedTheme(dark);
        _islandBackdrop?.SyncTheme(dark);
        SyncIslandBackdropWithTransparency();
        ApplyHostChrome(dark);
        ResizeIsland();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _closing = true;
        CancelPendingAi();
        // 先卸钩，避免回调摸已销毁宿主。在途回调靠 _disposed / epoch 再挡一层。
        UnregisterForegroundListener();
        UnregisterOutsideClickListener();
        try { _uiSettings.ColorValuesChanged -= OnColorValuesChanged; } catch { }
        try { _content.PinChanged -= OnPinChanged; } catch { }
        DetachIsland("panel-dispose");
        if (Native.IsWindow(_hwnd))
            Native.DestroyWindow(_hwnd);
        if (_wndProcPin.IsAllocated)
            _wndProcPin.Free();
        if (_winEventPin.IsAllocated)
            _winEventPin.Free();
        if (_mouseHookPin.IsAllocated)
            _mouseHookPin.Free();
        HudLog.Line("translation-host-disposed");
    }

    void Open(TranslationPanelProtocol.Message message)
    {
        if (_pinned && _hasPinnedRect)
        {
            // 钉住期间 OPEN 只恢复记住的矩形，不跟 caret / 显式点重放。
            int windowDpi = (int)Native.GetDpiForWindow(_hwnd);
            TranslationPanelAnchor.Result remembered = TranslationPanelAnchor.RestorePinned(
                _pinnedRect.Left,
                _pinnedRect.Top,
                _pinnedRect.Width,
                _pinnedRect.Height,
                windowDpi);
            ApplyPlacement(remembered);
        }
        else
        {
            TranslationPanelAnchor.Result place = TranslationPanelAnchor.Resolve(
                message.X,
                message.Y,
                message.Dpi,
                message.Source,
                allowRelocate: true);
            ApplyPlacement(place);
        }

        ApplySource(message.TextSource, message.Payload);
        ShowPanel();
    }

    void Copy(string requestedTarget)
    {
        TranslationCopy.Outcome copy = TranslationCopy.Resolve(requestedTarget, _source, _result);
        if (!copy.Ok)
        {
            HudLog.Line("translation-copy skipped target=" + copy.TargetToken
                + " requested=" + (requestedTarget ?? "")
                + " reason=" + copy.Reason
                + " source-ok=" + _source.Ok
                + " result-ok=" + _result.Ok);
            return;
        }

        bool written = Native.TryWriteClipboardUnicode(_hwnd, copy.Text);
        HudLog.Line("translation-copy target=" + copy.TargetToken
            + " ok=" + written
            + " chars=" + copy.CharCount
            + " requested=" + (requestedTarget ?? ""));
    }

    void Move(int hintX, int hintY, int hintDpi, string requestedSource)
    {
        if (_pinned)
        {
            HudLog.Line("translation-move skipped pinned=True");
            return;
        }

        TranslationPanelAnchor.Result place = TranslationPanelAnchor.Resolve(
            hintX,
            hintY,
            hintDpi,
            requestedSource,
            allowRelocate: true);
        ApplyPlacement(place);
        if (_visible)
            ShowPanel();
    }

    void Hide()
    {
        CancelPendingAi();
        _content.CloseMenu();
        Volatile.Write(ref _menuOpen, 0);
        if (_visible)
            NotifyAction(2);
        ResetActions();
        // 隐藏后旧的前台回调全部作废，避免 ShowNoActivate 的编辑器快照把新一轮面板关掉。
        Interlocked.Increment(ref _dismissEpoch);
        _openForeground = IntPtr.Zero;
        if (_pinned)
            RememberCurrentRectIfPinned();
        Native.HideNoActivate(_hwnd);
        _visible = false;
        UnregisterOutsideClickListener();
        HudLog.Line("translation-hide pinned=" + _pinned
            + " remembered=" + _hasPinnedRect
            + " rect=" + DescribePinnedRect());
    }

    void NotifyAction(int action)
    {
        if (_actionOwner != IntPtr.Zero && _actionRequest > 0)
        {
            bool posted = PostWorkflowMessage(_actionOwner, WorkflowMessage, new IntPtr(_actionRequest), new IntPtr(action));
            HudLog.Line("translation-action request=" + _actionRequest + " action=" + action + " posted=" + posted
                + " error=" + (posted ? 0 : Marshal.GetLastWin32Error()));
        }
    }

    void RequestSpeech()
    {
        if (_visible && _result.Ok)
            NotifyAction(1);
    }

    void ResetActions()
    {
        _actionOwner = IntPtr.Zero;
        _actionRequest = 0;
        _content.SetSpeechState(false, false);
        _content.SetWorkflowState(false, false);
    }

    void SetPinned(bool pinned)
    {
        _pinned = pinned;
        _content.SetPinned(pinned);
        RememberCurrentRectIfPinned();
        if (pinned) UnregisterOutsideClickListener();
        else if (_visible && _mouseHook == IntPtr.Zero) RegisterOutsideClickListener();
        HudLog.Line("translation-pin=" + pinned
            + " remembered=" + _hasPinnedRect
            + " rect=" + DescribePinnedRect());
    }

    void OnPinChanged(object? sender, EventArgs e)
    {
        _pinned = _content.IsPinned;
        RememberCurrentRectIfPinned();
        if (_pinned) UnregisterOutsideClickListener();
        else if (_visible && _mouseHook == IntPtr.Zero) RegisterOutsideClickListener();
        HudLog.Line("translation-pin=" + _pinned
            + " from=ui remembered=" + _hasPinnedRect
            + " rect=" + DescribePinnedRect());
    }

    void RememberCurrentRectIfPinned()
    {
        if (!_pinned)
        {
            _hasPinnedRect = false;
            _pinnedRect = default;
            return;
        }

        if (!Native.GetWindowRect(_hwnd, out Native.RECT rect))
            return;
        if (rect.Width <= 0 || rect.Height <= 0)
            return;
        _pinnedRect = rect;
        _hasPinnedRect = true;
    }

    string DescribePinnedRect()
    {
        if (!_hasPinnedRect)
            return "none";
        return _pinnedRect.Left + "," + _pinnedRect.Top
            + "-" + _pinnedRect.Right + "," + _pinnedRect.Bottom;
    }

    void ApplyPlacement(TranslationPanelAnchor.Result place)
    {
        Native.SetWindowPos(
            _hwnd,
            Native.HWND_TOPMOST,
            place.X,
            place.Y,
            place.Width,
            place.Height,
            Native.SWP_NOACTIVATE | Native.SWP_NOOWNERZORDER);
        ResizeIsland();

        Native.POINT cursor = Native.GetCursorPos();
        HudLog.Line("translation-place source=" + place.SourceToken
            + " x=" + place.X
            + " y=" + place.Y
            + " dpi=" + place.Dpi
            + " size=" + place.Width + "x" + place.Height
            + " anchor=" + place.AnchorX + "," + place.AnchorY
            + " raw=" + place.RawX + "," + place.RawY
            + " clamped=" + place.Clamped
            + " gap=" + place.Gap
            + " work=" + place.WorkArea.Left + "," + place.WorkArea.Top
            + "-" + place.WorkArea.Right + "," + place.WorkArea.Bottom
            + " reliable=" + place.Reliable
            + " allow-relocate=" + place.AllowRelocate
            + " cursor-now=" + cursor.X + "," + cursor.Y);
    }

    void ShowPanel()
    {
        // 打开时不抢焦点；没有 WS_EX_NOACTIVATE，点击后可以正常激活。
        // 材质 / 圆角跟芯片同一套：每次显示再钉一次宿主 chrome 和 Island 激活态。
        // ShowNoActivate 后前台仍是编辑器：这里只记下快照，不要用「前台不是我」立刻关。
        Interlocked.Increment(ref _dismissEpoch);
        IntPtr fgBefore = Native.GetForegroundWindow();
        _openForeground = RootWindow(fgBefore);
        if (Native.BelongsToWindow(_hwnd, _openForeground))
            _openForeground = IntPtr.Zero;
        ApplyHostChrome();
        Native.ShowNoActivate(_hwnd);
        _islandBackdrop?.ForceInputActive();
        TryIslandSiteChrome();
        _visible = true;
        if (!_pinned && _mouseHook == IntPtr.Zero)
            RegisterOutsideClickListener();
        IntPtr fgAfter = Native.GetForegroundWindow();
        HudLog.Line("translation-show hwnd=" + _hwnd.ToInt64()
            + " fg=" + fgAfter.ToInt64()
            + " open-fg=" + _openForeground.ToInt64()
            + " stole-focus=" + (fgAfter == _hwnd));
    }

    void BeginCaptionDrag()
    {
        if (_hwnd == IntPtr.Zero)
            return;
        Native.ReleaseCapture();
        Native.SendMessage(
            _hwnd,
            Native.WM_NCLBUTTONDOWN,
            new IntPtr(Native.HTCAPTION),
            IntPtr.Zero);
    }
}
