using System.Text.Json;
using AxionBox.Core.Config;
using AxionBox.Core.Theme;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;

namespace AxionBox.ImeHudWinUi;

/// <summary>Native settings with per-page drafts, serialized autosave and explicit reload.</summary>
internal sealed partial class AxionBoxSettingsWindow : Window
{
    readonly CancellationTokenSource _lifetime = new();
    readonly SemaphoreSlim _writer = new(1, 1);
    readonly SemaphoreSlim _loader = new(1, 1);
    readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    readonly InfoBar _error = new() { IsOpen = false, IsClosable = true, Severity = InfoBarSeverity.Error };
    readonly Button _recover = new();
    readonly Dictionary<string, string> _saveErrors = new();
    string? _errorPage;
    readonly Button _restore = new() { Content = "默认", Visibility = Visibility.Collapsed };
    readonly Button _reload = new() { Content = "重载", Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(8) };
    readonly NavigationView _navigation;
    readonly SettingsSearch _search;
    readonly Dictionary<string, Expander> _searchSections = new();
    int _searchNavigation;
    readonly TitleBar _titleBar;
    readonly TextBlock _pageTitle = new() { FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel _pageActions = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
    readonly StackPanel _brandName = new() { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
    readonly Dictionary<string, ModuleConfigurationForm> _moduleForms = new();
    readonly Dictionary<string, PreferenceSettingsForm> _preferenceForms = new();
    readonly Dictionary<string, ControlSettingsForm> _controlForms = new();
    readonly Dictionary<string, UIElement> _pages = new();
    readonly Dictionary<string, bool> _moduleValues = new();
    readonly Dictionary<string, bool> _moduleOriginals = new();
    readonly Dictionary<string, string> _moduleRevisions = new();
    readonly HashSet<string> _pending = new();
    readonly Dictionary<string, long> _resetPreferences = new();
    long _resetGeneration;
    int _switchGeneration;
    readonly Action? _controlsChanged;
    readonly bool _readOnlyProbe;
    readonly DispatcherQueueTimer _debounce;
    readonly DispatcherQueueTimer _reloadPoll;
    CredentialsSettingsForm? _credentials;
    string _controlsRevision = "";
    string _module = "general";
    Task _moduleLoad = Task.CompletedTask;
    bool _suppress;
    bool _closed;
    bool _allowClose;
    bool _closing;
    bool _brandLogoLoaded;
    bool _defaultsPreviewed;
    bool _reloading;
    bool _startingReload;
    bool _reloadRefreshing;
    int _saveActions;
    TaskCompletionSource<JsonElement>? _reloadCompletion;
    string _reloadId = "";
    DateTime _reloadStarted;
    IntPtr _windowIcon;
    internal bool WindowIconReady => _windowIcon != IntPtr.Zero;
    public bool SettingsLoaded { get; private set; }
    internal bool DefaultsPreviewed => _defaultsPreviewed;
    internal bool BrandLogoLoaded => _brandLogoLoaded;

    public AxionBoxSettingsWindow(Action? controlsChanged = null, bool readOnlyProbe = false)
    {
        _controlsChanged = controlsChanged; _readOnlyProbe = readOnlyProbe;
        Title = "工具箱设置";
        IntPtr hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Native.SyncWindowTitleTheme(hwnd); HudApp.TryEnsureControlsResources("settings-window");
        _reload.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        _titleBar = new TitleBar { Title = Title, IsPaneToggleButtonVisible = true,
            IconSource = new ImageIconSource { ImageSource = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "axionbox-logo.png"))) } };
        _navigation = new NavigationView { PaneDisplayMode = NavigationViewPaneDisplayMode.Auto, IsSettingsVisible = false,
            IsBackButtonVisible = NavigationViewBackButtonVisible.Collapsed, OpenPaneLength = 240, CompactModeThresholdWidth = 600,
            ExpandedModeThresholdWidth = 880, IsPaneToggleButtonVisible = false, IsTitleBarAutoPaddingEnabled = false, AlwaysShowHeader = false };
        _navigation.Resources["NavigationViewContentPresenterMargin"] = new Thickness(0);
        _search = new SettingsSearch(RevealSearchAsync, message => { if (!_closed) _status.Text = message; }, _lifetime.Token);
        _navigation.AutoSuggestBox = _search.Box;
        _titleBar.PaneToggleRequested += (_, _) => _navigation.IsPaneOpen = !_navigation.IsPaneOpen;
        var pageHeader = new Grid { ColumnSpacing = 16, Margin = new Thickness(24, 20, 24, 12) };
        pageHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pageHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleGroup = new Grid { ColumnSpacing = 12, HorizontalAlignment = HorizontalAlignment.Left };
        titleGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleGroup.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_restore, 1);
        titleGroup.Children.Add(_pageTitle); titleGroup.Children.Add(_restore);
        _restore.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(_restore, "恢复当前功能的默认设置，保留翻译密钥");
        pageHeader.Children.Add(titleGroup); Grid.SetColumn(_pageActions, 1); pageHeader.Children.Add(_pageActions);
        pageHeader.SizeChanged += (_, _) => _pageTitle.MaxWidth = Math.Max(64, pageHeader.ActualWidth - 140);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(pageHeader); Grid.SetRow(_scroll, 1); root.Children.Add(_scroll);
        var feedback = new StackPanel { Spacing = 4, Padding = new Thickness(24, 4, 24, 12) };
        AutomationProperties.SetLiveSetting(_status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        feedback.Children.Add(_status); feedback.Children.Add(_error); Grid.SetRow(feedback, 2); root.Children.Add(feedback);
        _error.ActionButton = _recover;
        _recover.Click += async (_, _) => await RecoverAsync();
        _navigation.Content = root; _navigation.PaneFooter = _reload;
        AddNavigationItem("常规", "general", Symbol.Setting);
        AddNavigationItem("功能与快捷键", "hotkeys", Symbol.Keyboard);
        _navigation.MenuItems.Add(new NavigationViewItemSeparator());
        AddNavigationItem("翻译设置", "translate", Symbol.Globe);
        AddNavigationItem("朗读设置", "tts", Symbol.Volume);
        AddNavigationItem("截图识别", "ocr", Symbol.Camera);
        AddNavigationItem("截图与录屏", "capture", Symbol.Video);
        AddNavigationItem("Raycast 脚本", "raycast", Symbol.AllApps);
        _navigation.MenuItems.Add(new NavigationViewItemSeparator());
        AddNavigationItem("音频切换", "audio", Symbol.Switch);
        AddNavigationItem("主题、壁纸与背光", "theme", Symbol.Pictures);
        AddNavigationItem("电源与唤醒", "power", Symbol.Clock);
        AddNavigationItem("氛围灯", "rgb", Symbol.Highlight);
        AutomationProperties.SetName(_navigation, "设置分类导航");
        _navigation.PaneHeader = CreateBrandHeader();
        _navigation.PaneOpened += (_, _) => UpdateBrandHeader(); _navigation.PaneClosed += (_, _) => UpdateBrandHeader();
        _navigation.DisplayModeChanged += (_, _) => UpdateBrandHeader();
        var windowRoot = new Grid(); windowRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        windowRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        windowRoot.Children.Add(_titleBar); Grid.SetRow(_navigation, 1); windowRoot.Children.Add(_navigation);
        Content = windowRoot; ExtendsContentIntoTitleBar = true; SetTitleBar(_titleBar); AppWindow.IsShownInSwitchers = true;
        var findSettings = new KeyboardAccelerator { Key = Windows.System.VirtualKey.F, Modifiers = Windows.System.VirtualKeyModifiers.Control };
        findSettings.Invoked += (_, args) => { _navigation.IsPaneOpen = true; _search.Box.Focus(FocusState.Keyboard); args.Handled = true; };
        windowRoot.KeyboardAccelerators.Add(findSettings);
        double scale = Math.Max(96, Native.GetDpiForWindow(hwnd)) / 96.0;
        Native.RECT work = Native.TryGetWindowWorkArea(hwnd, out var area) ? area : Native.GetPrimaryWorkArea();
        int width = Math.Min((int)(1040 * scale), Math.Max(320, work.Width - 40));
        int height = Math.Min((int)(800 * scale), Math.Max(320, work.Height - 40));
        AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - width) / 2, work.Top + (work.Height - height) / 2, width, height));
        _debounce = DispatcherQueue.CreateTimer(); _debounce.Interval = TimeSpan.FromMilliseconds(650); _debounce.IsRepeating = false;
        _debounce.Tick += async (_, _) =>
        {
            // Do not commit partial numbers, paths, endpoints or credentials while typing.
            if (FocusManager.GetFocusedElement(windowRoot.XamlRoot) is TextBox or PasswordBox) return;
            await FlushAsync();
        };
        windowRoot.LostFocus += (_, _) => { if (_pending.Count > 0) { _debounce.Stop(); _debounce.Start(); } };
        Activated += (_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated && _pending.Count > 0) _ = FlushAsync(); };
        windowRoot.KeyDown += (sender, args) => { if (args.Key == Windows.System.VirtualKey.Enter && _pending.Count > 0) _ = FlushAsync(); };
        _reloadPoll = DispatcherQueue.CreateTimer(); _reloadPoll.Interval = TimeSpan.FromSeconds(1);
        _reloadPoll.Tick += async (_, _) => await RefreshReloadAsync();
        _reload.Click += async (_, _) => await ApplyReloadAsync();
        _restore.Click += async (_, _) => await RestoreDefaultsAsync();
        _navigation.SelectionChanged += (_, _) => _moduleLoad = SwitchModuleAsync();
        AppWindow.Closing += (sender, args) =>
        {
            if (_allowClose || _readOnlyProbe) return;
            args.Cancel = true;
            if (!_closing) _ = CloseAfterSaveAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _debounce.Stop();
            _reloadPoll.Stop();
            _lifetime.Cancel();
            _reloadCompletion?.TrySetCanceled(_lifetime.Token);
            _pages.Clear();
            _moduleForms.Clear();
            _preferenceForms.Clear();
            _controlForms.Clear();
            _searchSections.Clear();
            _credentials = null;
            try { Content = null; } catch { }
            AxionBoxTray.ReleaseWindowIcon(_windowIcon);
            _windowIcon = IntPtr.Zero;
            HudLog.Line("settings-closed");
        };
        _ = InitializeWindowIconAsync();
        SelectModule("general");
    }

    void AddNavigationItem(string label, string module, Symbol symbol) => _navigation.MenuItems.Add(new NavigationViewItem { Content = label, Tag = module, Icon = new SymbolIcon(symbol) });
    void SelectModule(string module) => _navigation.SelectedItem = _navigation.MenuItems.OfType<NavigationViewItem>().Single(item => (string)item.Tag == module);
    async Task RevealSearchAsync(SettingsSearchItem item)
    {
        int generation = ++_searchNavigation;
        SelectModule(item.Page); await _moduleLoad;
        if (_closed || _module != item.Page || generation != _searchNavigation) return;
        if (!_pages.ContainsKey(item.Page)) { _status.Text = "此页未能载入，请检查配置后重新读取。"; return; }
        FrameworkElement? target = item.Kind switch
        {
            "field" => _moduleForms.GetValueOrDefault(item.Page)?.Reveal(item.Target),
            "preference" => _preferenceForms.GetValueOrDefault(item.Page)?.Reveal(item.Target),
            "control" => _controlForms.GetValueOrDefault(item.Page)?.Reveal(item.Target),
            "credential" => _credentials?.Reveal(item.Target),
            "module" => _pageActions.Children.OfType<ToggleSwitch>().FirstOrDefault(element => AutomationProperties.GetAutomationId(element) == item.Target),
            "section" => _searchSections.GetValueOrDefault(item.Page + ":" + item.Target),
            _ => null,
        };
        if (item.Kind == "page") _scroll.ChangeView(null, 0, null, true);
        else if (target == null) { _status.Text = "此设置暂时无法定位，可从当前分类继续查找。"; return; }
        if (target is Expander expander) expander.IsExpanded = true;
        if (target != null)
        {
            for (int i = 0; i < 20 && !target.IsLoaded && !_closed; i++) await Task.Delay(25);
            if (_closed || _module != item.Page || generation != _searchNavigation) return;
            if (!target.IsLoaded) { _status.Text = "设置控件尚未就绪，可稍后重试搜索。"; return; }
            if (target is Control control && control.IsEnabled) control.Focus(FocusState.Programmatic);
            if (item.Kind != "module" && !_pageActions.Children.Contains(target))
            {
                // Expansion and editor focus can each request scrolling. Correct
                // after layout settles so the target stays clear of the footer.
                double previousExtent = -1; int stable = 0;
                for (int i = 0; i < 12; i++)
                {
                    var rectangle = new Windows.Foundation.Rect(0, 0, target.ActualWidth,
                        target is Expander || target.ActualHeight > _scroll.ViewportHeight * .7 ? Math.Min(48, target.ActualHeight) : target.ActualHeight);
                    target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .5, TargetRect = rectangle });
                    await Task.Delay(35);
                    if (_closed || _module != item.Page || generation != _searchNavigation) return;
                    var visible = target.TransformToVisual(_scroll).TransformBounds(rectangle);
                    bool inside = visible.Top >= 4 && visible.Bottom <= _scroll.ViewportHeight - 4;
                    stable = inside && Math.Abs(previousExtent - _scroll.ExtentHeight) < 1 ? stable + 1 : 0;
                    previousExtent = _scroll.ExtentHeight;
                    if (stable >= 2) break;
                }
            }
        }
        _status.Text = "已定位：" + item.Label;
    }
    UIElement CreateBrandHeader()
    {
        var logo = new Image { Width = 32, Height = 32 };
        AutomationProperties.SetName(logo, "AxionBox 工具箱 Logo");
        logo.ImageOpened += (_, _) => _brandLogoLoaded = true;
        logo.ImageFailed += (_, _) => HudLog.Line("settings-brand-logo=failed");
        logo.Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "axionbox-logo.png")));
        _brandName.Children.Add(new TextBlock { Text = "AxionBox", FontSize = 18 });
        _brandName.Children.Add(new TextBlock { Text = "工具箱设置", FontSize = 12 });
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(8, 12, 8, 16) };
        panel.Children.Add(logo); panel.Children.Add(_brandName); return panel;
    }
    void UpdateBrandHeader() => _brandName.Visibility = _navigation.IsPaneOpen ? Visibility.Visible : Visibility.Collapsed;
    async Task InitializeWindowIconAsync()
    {
        try { IntPtr icon = await AxionBoxTray.LoadWindowIconAsync(); if (_closed) { AxionBoxTray.ReleaseWindowIcon(icon); return; }
            try { AppWindow.SetIcon(Microsoft.UI.Win32Interop.GetIconIdFromIcon(icon)); } catch { AxionBoxTray.ReleaseWindowIcon(icon); throw; }
            _windowIcon = icon;
        } catch (Exception error) { HudLog.Line("settings-window-icon=failed kind=" + error.GetType().Name); }
    }
    internal void SyncTitleTheme()
    {
        if (_closed) return;
        Native.SyncWindowTitleTheme(WinRT.Interop.WindowNative.GetWindowHandle(this));
        if (Content is FrameworkElement root)
            root.RequestedTheme = Native.AppsUseDarkMode() ? ElementTheme.Dark : ElementTheme.Light;
    }

    async Task EnsureControlsAsync()
    {
        if (_controlsRevision.Length > 0) return;
        JsonElement data = await PreferencesBridge.RunControlsAsync(null, _lifetime.Token);
        _controlsRevision = data.GetProperty("revision").GetString()!;
        foreach (var item in data.GetProperty("modules").EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            _moduleValues[id] = _moduleOriginals[id] = data.GetProperty("values").GetProperty("module_" + id + "_enabled").GetBoolean();
            _moduleRevisions[id] = _controlsRevision;
        }
    }

    sealed record PrefetchedPageData(
        JsonElement? Controls = null,
        JsonElement? Config = null,
        JsonElement? Preferences = null,
        JsonElement? Credentials = null);

    async Task SwitchModuleAsync(PrefetchedPageData? prefetched = null)
    {
        if (_navigation.SelectedItem is not NavigationViewItem selected) return;
        int myGen = ++_switchGeneration;
        string page = (string)selected.Tag; _module = page; _pageTitle.Text = selected.Content?.ToString();
        _scroll.Content = null; _pageActions.Children.Clear(); _restore.Visibility = Visibility.Collapsed;
        _status.Text = "正在读取设置…"; _error.IsOpen = false;
        try
        {
            await _loader.WaitAsync();
            try
            {
            await EnsureControlsAsync();
            if (!_pages.ContainsKey(page))
            {
                if (page is "general" or "hotkeys")
                {
                    JsonElement controlsData = prefetched?.Controls ?? await PreferencesBridge.RunControlsAsync(null, _lifetime.Token);
                    var form = new ControlSettingsForm(controlsData, page);
                    if (page == "general")
                    {
                        var scenes = new SceneProfileSettingsForm(_lifetime.Token, async () => await RereadAsync("general")).Root;
                        var diagnostic = new DiagnosticSettingsForm(_lifetime.Token).Root;
                        var maintenance = new MaintenanceSettingsForm(_lifetime.Token, RunMaintenanceReloadAsync,
                            module => _moduleValues.GetValueOrDefault(module) && !_reloading && !_startingReload, SelectModule,
                            () => PreferencesBridge.RunMaintenanceCenterAsync(_lifetime.Token),
                            () => PreferencesBridge.RequestMaintenanceCancelAsync(_lifetime.Token)).Root;
                        var transfer = CreateConfigTransferCard();
                        var rdpCard = CreateRdpProfilesCard();
                        var startupCard = CreateStartupToggleCard();
                        form.Root.Children.Add(startupCard); form.Root.Children.Add(scenes); form.Root.Children.Add(rdpCard); form.Root.Children.Add(transfer); form.Root.Children.Add(diagnostic); form.Root.Children.Add(maintenance);
                        _searchSections["general:startup"] = startupCard; _searchSections["general:scenes"] = scenes; _searchSections["general:rdp"] = rdpCard; _searchSections["general:transfer"] = transfer; _searchSections["general:diagnostics"] = diagnostic; _searchSections["general:maintenance"] = maintenance;
                    }
                    form.Edited += () => Edited(page); _controlForms[page] = form; _pages[page] = form.Root;
                }
                else
                {
                    var panel = new StackPanel { Spacing = 0 };
                    // Parallelize independent read-only helper queries to cut page open latency by ~60%.
                    Task<JsonElement>? prefTask = page is "translate" or "tts"
                        ? (prefetched?.Preferences is { } pf ? Task.FromResult(pf) : PreferencesBridge.RunAsync(null, _lifetime.Token))
                        : null;
                    Task<JsonElement>? credTask = page == "translate"
                        ? (prefetched?.Credentials is { } cr ? Task.FromResult(cr) : PreferencesBridge.RunCredentialsAsync(null, _lifetime.Token))
                        : null;
                    Task<JsonElement> cfgTask = prefetched?.Config is { } cf
                        ? Task.FromResult(cf)
                        : PreferencesBridge.RunConfigurationAsync(page, null, _lifetime.Token);

                    if (prefTask != null && credTask != null) await Task.WhenAll(prefTask, credTask, cfgTask);
                    else if (prefTask != null) await Task.WhenAll(prefTask, cfgTask);
                    else await cfgTask;

                    if (prefTask != null)
                    {
                        var basics = new PreferenceSettingsForm(await prefTask, page, AppWindow);
                        basics.Edited += () => Edited(page); _preferenceForms[page] = basics; panel.Children.Add(basics.Root);
                    }
                    if (credTask != null)
                    {
                        _credentials = new CredentialsSettingsForm(await credTask);
                        _credentials.Edited += () => Edited(page);
                        _credentials.ClearRequested += provider => _ = ClearCredentialAsync(provider);
                        panel.Children.Add(_credentials.Root);
                    }
                    if (page == "theme") panel.Children.Add(CreateThemeQuickActions());
                    if (page == "translate") { panel.Children.Add(CreateTranslationHistoryCard()); panel.Children.Add(CreateAiPromptsCard()); }
                    if (page == "tts") panel.Children.Add(CreateTtsSherpaStatusCard());
                    if (page == "rgb") panel.Children.Add(CreateRgbStatusCard());
                    var advanced = new ModuleConfigurationForm(await cfgTask, AppWindow,
                        page is "translate" or "tts" ? "高级设置" : null);
                    advanced.Edited += () => Edited(page); _moduleForms[page] = advanced; panel.Children.Add(advanced.Root); _pages[page] = panel;
                    if (page == "capture")
                    {
                        var activity = new CaptureActivitySettingsForm(_lifetime.Token).Root;
                        panel.Children.Add(activity); _searchSections["capture:capture_activity"] = activity.Children.OfType<Expander>().Single();
                    }
                    if (page == "raycast") panel.Children.Add(CreateRaycastLinks());
                }
            }
            }
            finally { _loader.Release(); }
            if (_closed || page != _module || myGen != _switchGeneration) return;
            _scroll.Content = _pages[page]; RebuildModuleSwitch(); UpdateDefault(); _status.Text = "修改后自动保存。";
            SettingsLoaded = true;
            if (_navigation.DisplayMode != NavigationViewDisplayMode.Expanded) _navigation.IsPaneOpen = false;
            await RefreshReloadAsync();
            if (!_readOnlyProbe) await FlushAsync();
        }
        catch { if (!_closed && page == _module && myGen == _switchGeneration) ShowError("无法读取此页，请检查本地配置后重新读取。已有输入保留。", page); }
    }
    void RebuildModuleSwitch()
    {
        _pageActions.Children.Clear();
        if (_module == "raycast" && _moduleForms.GetValueOrDefault("raycast")?.HeaderToggle is { } header)
        {
            ToolTipService.SetToolTip(header, "启用或关闭仓库内的 Raycast 命令；打开设置始终可用");
            _pageActions.Children.Add(header); return;
        }
        if (!_moduleValues.TryGetValue(_module, out bool value)) return;
        string page = _module; var toggle = SettingsUi.Toggle(value);
        AutomationProperties.SetName(toggle, "启用" + _pageTitle.Text); AutomationProperties.SetAutomationId(toggle, "module_" + page + "_enabled");
        ToolTipService.SetToolTip(toggle, "启用或关闭此功能，自动保存");
        toggle.Toggled += (_, _) => { _moduleValues[page] = toggle.IsOn; Edited(page); };
        _pageActions.Children.Add(toggle);
    }
    Expander CreateRaycastLinks()
    {
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(SettingsUi.Hint("脚本使用同一份功能配置。这里的入口开关仅控制 Raycast，不关闭 AHK；下面打开已有设置页继续配置。"));
        foreach (var (page, label) in new[] { ("capture", "截图与录屏"), ("ocr", "截图识别"), ("translate", "翻译设置"),
            ("tts", "朗读设置"), ("theme", "壁纸与主题"), ("rgb", "灯光与设备"), ("general", "诊断与维护") })
        {
            var button = new Button { Content = "设置" }; string destination = page;
            AutomationProperties.SetName(button, "Raycast 相关设置：" + label); button.Click += (_, _) => SelectModule(destination);
            content.Children.Add(SettingsUi.Card(SettingsUi.Row(label, button)));
        }
        return new Expander { Header = "相关功能设置", Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(24, 0, 24, 20) };
    }
}
