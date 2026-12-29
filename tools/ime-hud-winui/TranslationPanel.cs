using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace AxionBox.ImeHudWinUi;

/// <summary>
/// 翻译面板 Island 内容。独立于 32×32 IME 芯片，可点击、可钉住、可拖动。
/// 骨架只放原文 / 译文占位，不接选区，不接翻译后端。
/// 视觉已定稿，不要改尺寸、padding、图标 path、标题次级色和分隔线。
/// </summary>
internal sealed partial class TranslationPanel
{
    // 定稿：标题栏 32，按钮 24，图标 16，标题字 12，stroke 1.32。
    const double IconDip = 16;
    const double ButtonDip = 24;
    const double CaptionDip = 32;
    const double CaptionFontDip = 12;
    const double StrokeDip = 1.32;

    readonly Grid _root;
    readonly Border _dragRegion;
    readonly ToggleButton _pinButton;
    readonly Button _copyResultButton;
    readonly Button _closeButton;
    readonly Button _speechButton;
    readonly MenuFlyoutItem _retry = new() { Text = "重试失败段 / 重新翻译", IsEnabled = false };
    readonly MenuFlyoutItem _sourceSpeech = new() { Text = "朗读原文", IsEnabled = false };
    readonly MenuFlyoutSubItem _targetLanguage = new() { Text = "切换目标语言", IsEnabled = false };
    readonly MenuFlyoutSubItem _speechRateMenu = new() { Text = "朗读语速" };
    readonly MenuFlyoutItem _copyBoth = new() { Text = "复制原文与译文", IsEnabled = false };
    readonly MenuFlyoutItem _exportMarkdown = new() { Text = "导出对照文本 (.md)", IsEnabled = false };
    readonly MenuFlyoutSubItem _aiMenu = new() { Text = "AI 快捷指令" };
    readonly MenuFlyoutSubItem _historyMenu = new() { Text = "本地翻译历史" };
    readonly MenuFlyout _menu = new();
    readonly TextBlock _progress = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 0, 12, 4), Visibility = Visibility.Collapsed };
    readonly Grid _followUpBar;
    readonly TextBox _followUpInput;
    bool _speechReady;
    bool _speechPlaying;
    readonly FrameworkElement _iconPinOutline;
    readonly FrameworkElement _iconPinFilled;
    readonly TextBlock _sourceText;
    readonly TextBlock _resultText;

    TranslationSource.Result _source = TranslationSource.Empty();
    TranslationResult.Result _result = TranslationResult.Empty();

    public FrameworkElement Root => _root;

    public event EventHandler? PinChanged;
    public event EventHandler? CloseRequested;
    public event EventHandler<string>? CopyRequested;
    public event EventHandler? DragRequested;
    public event EventHandler? SpeechRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler<int>? WorkflowActionRequested;
    public event EventHandler<bool>? MenuStateChanged;
    public event EventHandler? ExportRequested;
    public event EventHandler<(string Source, string Result)>? HistoryEntrySelected;
    public event EventHandler<string>? AiActionRequested;
    public event EventHandler<string>? FollowUpSubmitted;
    public event EventHandler? ResetFollowUpRequested;

    public bool IsPinned => _pinButton.IsChecked == true;
    public TranslationSource.Result CurrentSource => _source;
    public TranslationResult.Result CurrentResult => _result;

    public TranslationPanel()
    {
        _root = new Grid
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 定稿标题栏：32 DIP 高，padding 12,0,4,0。右边距不要再往圆角内沿收。
        var caption = new Grid
        {
            Height = CaptionDip,
            Padding = new Thickness(12, 0, 4, 0)
        };

        // 整条标题栏可拖；按钮自己命中，不会落到这块 Border 上。
        _dragRegion = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        _dragRegion.PointerPressed += OnDragPressed;
        caption.Children.Add(_dragRegion);

        // 定稿标题：12 DIP + TextFillColorSecondaryBrush，不要跟正文抢主前景。
        TextBlock title = BuildCaptionTitle("翻译");
        caption.Children.Add(title);

        // 未钉：空心图钉，跟标题栏前景。
        _iconPinOutline = BuildIcon(PinGlyphXaml(pinned: false), fallback: BuildPinFallback(pinned: false));
        // 已钉：ToggleButton 选中底是实色，图标必须用白色，不能再跟 TextFillColorPrimary。
        _iconPinFilled = BuildIcon(PinGlyphXaml(pinned: true), fallback: BuildPinFallback(pinned: true));
        _iconPinFilled.Visibility = Visibility.Collapsed;

        var pinGlyph = new Grid
        {
            Width = IconDip,
            Height = IconDip
        };
        pinGlyph.Children.Add(_iconPinOutline);
        pinGlyph.Children.Add(_iconPinFilled);

        _pinButton = MakeChromeButton<ToggleButton>(pinGlyph);
        _pinButton.Margin = new Thickness(0, 0, 2, 0);
        _pinButton.Click += (_, _) =>
        {
            SyncPinVisual();
            PinChanged?.Invoke(this, EventArgs.Empty);
        };

        FrameworkElement closeGlyph = BuildIcon(
            """
            <Path Data="M4.2,4.2 L11.8,11.8"
                  Fill="Transparent"
                  Stroke="{ThemeResource TextFillColorPrimaryBrush}"
                  StrokeThickness="1.32"
                  StrokeStartLineCap="Round"
                  StrokeEndLineCap="Round"/>
            <Path Data="M11.8,4.2 L4.2,11.8"
                  Fill="Transparent"
                  Stroke="{ThemeResource TextFillColorPrimaryBrush}"
                  StrokeThickness="1.32"
                  StrokeStartLineCap="Round"
                  StrokeEndLineCap="Round"/>
            """,
            fallback: BuildCloseFallback());
        _closeButton = MakeChromeButton<Button>(closeGlyph);
        ToolTipService.SetToolTip(_closeButton, "关闭");
        AutomationProperties.SetName(_closeButton, "关闭");
        _closeButton.Click += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);

        // 复制只出译文。放在钉住左边，空占位禁用，避免覆盖用户剪贴板。
        _copyResultButton = MakeCopyButton("result", "复制译文");
        _copyResultButton.Margin = new Thickness(0, 0, 2, 0);

        _speechButton = MakeChromeButton<Button>(SpeechGlyph(false));
        _speechButton.Margin = new Thickness(0, 0, 2, 0);
        _speechButton.Click += (_, _) => SpeechRequested?.Invoke(this, EventArgs.Empty);
        _speechButton.AccessKey = "R";
        SetSpeechState(false, false);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        buttons.Children.Add(_speechButton);
        var more = MakeChromeButton<Button>(new FontIcon { Glyph = "\uE712", FontSize = IconDip });
        AutomationProperties.SetName(more, "更多翻译操作");
        ToolTipService.SetToolTip(more, "更多操作");
        var menu = _menu;
        menu.Opening += (_, _) =>
        {
            PopulateAiMenu();
            PopulateHistoryMenu();
        };
        menu.Opened += (_, _) => MenuStateChanged?.Invoke(this, true);
        menu.Closed += (_, _) => MenuStateChanged?.Invoke(this, false);
        _retry.Click += (_, _) => WorkflowActionRequested?.Invoke(this, 3);
        _sourceSpeech.Click += (_, _) => WorkflowActionRequested?.Invoke(this, 4);
        _copyBoth.Click += (_, _) => CopyRequested?.Invoke(this, "both");
        _exportMarkdown.Click += (_, _) => ExportRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(_retry);
        menu.Items.Add(_sourceSpeech);
        foreach (var option in new[] { ("译成中文", 5), ("译成英文", 6), ("中英自动互译", 7) })
        {
            var item = new MenuFlyoutItem { Text = option.Item1 };
            int action = option.Item2;
            item.Click += (_, _) => WorkflowActionRequested?.Invoke(this, action);
            _targetLanguage.Items.Add(item);
        }
        menu.Items.Add(_targetLanguage);
        PopulateSpeechRateMenu();
        menu.Items.Add(_speechRateMenu);
        PopulateAiMenu();
        menu.Items.Add(_aiMenu);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(_copyBoth);
        menu.Items.Add(_exportMarkdown);
        menu.Items.Add(_historyMenu);
        menu.Items.Add(new MenuFlyoutSeparator());
        var settings = new MenuFlyoutItem { Text = "工具箱设置" };
        settings.Click += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(settings);
        more.Flyout = menu;
        buttons.Children.Add(more);
        buttons.Children.Add(_copyResultButton);
        buttons.Children.Add(_pinButton);
        buttons.Children.Add(_closeButton);
        caption.Children.Add(buttons);
        Grid.SetRow(caption, 0);
        _root.Children.Add(caption);
        AutomationProperties.SetLiveSetting(_progress, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        Grid.SetRow(_progress, 1);
        _root.Children.Add(_progress);
        SyncPinVisual();

        _sourceText = BuildBody(TranslationSource.Empty().DisplayText);
        var sourceView = new ScrollViewer
        {
            Padding = new Thickness(12, 8, 12, 8),
            Content = _sourceText
        };
        Grid.SetRow(sourceView, 2);
        _root.Children.Add(sourceView);

        // 分隔线走 ThemeResource，不要写死 Gray。资源挂不上才退回半透明灰。
        FrameworkElement divider = BuildDivider();
        Grid.SetRow(divider, 3);
        _root.Children.Add(divider);

        _resultText = BuildBody(TranslationResult.Empty().DisplayText);
        var resultView = new ScrollViewer
        {
            Padding = new Thickness(12, 8, 12, 12),
            Content = _resultText
        };
        Grid.SetRow(resultView, 4);
        _root.Children.Add(resultView);

        _followUpBar = new Grid
        {
            Padding = new Thickness(10, 4, 10, 8),
            ColumnSpacing = 6,
            Visibility = Visibility.Collapsed
        };
        _followUpBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _followUpBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _followUpInput = new TextBox
        {
            PlaceholderText = "继续追问 AI… (Enter 发送)",
            FontSize = 12,
            MinHeight = 28
        };
        _followUpInput.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                SubmitFollowUp();
            }
        };
        var sendBtn = MakeChromeButton<Button>(new FontIcon { Glyph = "\uE724", FontSize = 12 });
        ToolTipService.SetToolTip(sendBtn, "发送追问");
        AutomationProperties.SetName(sendBtn, "发送追问");
        sendBtn.Click += (_, _) => SubmitFollowUp();
        Grid.SetColumn(_followUpInput, 0);
        Grid.SetColumn(sendBtn, 1);
        _followUpBar.Children.Add(_followUpInput);
        _followUpBar.Children.Add(sendBtn);
        Grid.SetRow(_followUpBar, 5);
        _root.Children.Add(_followUpBar);

        // Esc 关面板。不抢 IME 芯片热键，不接线 AHK。定位 / 原文 / 译文来源只写日志，不画在面板上。
        var escape = new KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.Escape
        };
        escape.Invoked += (_, args) =>
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            args.Handled = true;
        };
        _root.KeyboardAccelerators.Add(escape);

        var openFollowUp = new KeyboardAccelerator
        {
            Key = (Windows.System.VirtualKey)191, // '/'
            Modifiers = Windows.System.VirtualKeyModifiers.Control
        };
        openFollowUp.Invoked += (_, args) =>
        {
            if (_source.Ok)
            {
                SetPinned(true);
                PinChanged?.Invoke(this, EventArgs.Empty);
                _followUpBar.Visibility = Visibility.Visible;
                _followUpInput.Focus(FocusState.Programmatic);
                args.Handled = true;
            }
        };
        _root.KeyboardAccelerators.Add(openFollowUp);
        SyncCopyButtons();
    }

    public void SetPinned(bool pinned)
    {
        if (_pinButton.IsChecked != pinned)
            _pinButton.IsChecked = pinned;
        SyncPinVisual();
    }

    public void SetRequestedTheme(bool dark)
    {
        ElementTheme next = dark ? ElementTheme.Dark : ElementTheme.Light;
        if (_root.RequestedTheme != next)
            _root.RequestedTheme = next;
    }

    /// <summary>
    /// 只填原文。默认把译文打回 Empty，避免旧译文看起来像已经译完。
    /// 明确 keepResult 时才保留当前译文（给后续可能的增量刷新用）。
    /// </summary>
    public void SetSource(TranslationSource.Result source, bool keepResult = false)
    {
        CloseMenu();
        _progress.Visibility = Visibility.Collapsed;
        _followUpBar.Visibility = Visibility.Collapsed;
        _source = source;
        ApplyBody(_sourceText, source.Ok, source.DisplayText);
        if (!keepResult)
            SetResult(TranslationResult.Empty());
        else
            SyncCopyButtons();
    }

    public void CloseMenu() => _menu.Hide();

    public void SetWorkflowState(bool bound, bool busy, bool speaking = false)
    {
        _sourceSpeech.Text = speaking ? "停止朗读" : "朗读原文";
        _retry.IsEnabled = bound && !busy && _source.Ok;
        _sourceSpeech.IsEnabled = bound && _source.Ok;
        _targetLanguage.IsEnabled = bound && _source.Ok;
    }

    public void SetProgress(int completed, int total, int failed)
    {
        _progress.Text = failed > 0 ? $"已完成 {completed}/{total} 段 · {failed} 段失败，可重试"
            : completed == total ? $"翻译完成 · {total} 段" : $"翻译进度 {completed}/{total} 段";
        _progress.Visibility = Visibility.Visible;
    }

    public void SetFollowUpStatus(int turnCount, bool busy)
    {
        if (turnCount <= 0 && !busy)
        {
            _progress.Visibility = Visibility.Collapsed;
            return;
        }
        _progress.Text = busy
            ? $"第 {turnCount} 轮 AI 追问处理中…"
            : $"已完成第 {turnCount} 轮 AI 追问（可继续输入或清空上下文）";
        _progress.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 只填译文占位。不调用翻译服务，也不把原文拷过来。
    /// </summary>
    public void SetResult(TranslationResult.Result result)
    {
        _result = result;
        ApplyBody(_resultText, result.Ok, result.DisplayText);
        SyncCopyButtons();
    }

    void SyncPinVisual()
    {
        bool pinned = IsPinned;
        _iconPinOutline.Visibility = pinned ? Visibility.Collapsed : Visibility.Visible;
        _iconPinFilled.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
        string label = pinned ? "取消钉住" : "钉住";
        ToolTipService.SetToolTip(_pinButton, label);
        AutomationProperties.SetName(_pinButton, label);
    }

    public void SetSpeechState(bool ready, bool playing)
    {
        _speechReady = ready;
        if (_speechPlaying != playing)
            _speechButton.Content = SpeechGlyph(playing);
        _speechPlaying = playing;
        _speechButton.IsEnabled = ready && _result.Ok;
        string label = playing ? "停止朗读" : "朗读译文";
        if (!_speechButton.IsEnabled)
            label += "（等待译文）";
        ToolTipService.SetToolTip(_speechButton, label);
        AutomationProperties.SetName(_speechButton, label);
        AutomationProperties.SetHelpText(_speechButton, "朗读当前译文；再次按下停止。快捷键 Alt+R。");
        AutomationProperties.SetItemStatus(_speechButton, playing ? "正在朗读" : ready ? "可朗读" : "等待译文");
    }
}
