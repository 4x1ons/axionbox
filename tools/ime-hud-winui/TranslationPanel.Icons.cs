using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace AxionBox.ImeHudWinUi;

internal sealed partial class TranslationPanel
{
    static FrameworkElement SpeechGlyph(bool playing)
    {
        string data = playing ? "M4,4 H12 V12 H4 Z" : "M5,3.5 L12.5,8 L5,12.5 Z";
        return BuildIcon("<Path Data=\"" + data + "\" Fill=\"Transparent\" Stroke=\"{ThemeResource TextFillColorPrimaryBrush}\" StrokeThickness=\"1.32\" StrokeLineJoin=\"Round\"/>",
            fallback: new TextBlock { Text = playing ? "■" : "▷", FontSize = IconDip });
    }

    void OnDragPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.OriginalSource is DependencyObject origin
            && (IsInside(_speechButton, origin)
                || IsInside(_copyResultButton, origin)
                || IsInside(_pinButton, origin)
                || IsInside(_closeButton, origin)))
        {
            return;
        }
        DragRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 按钮只复制译文。空占位禁用，避免覆盖用户剪贴板。
    /// </summary>
    void SyncCopyButtons()
    {
        TranslationCopy.Outcome resultCopy = TranslationCopy.Resolve("result", _source, _result);
        ApplyCopyButton(_copyResultButton, resultCopy.Ok, "复制译文");
        bool bothOk = _source.Ok && _result.Ok;
        _copyBoth.IsEnabled = bothOk;
        _exportMarkdown.IsEnabled = bothOk;
        SetSpeechState(_speechReady, _speechPlaying);
    }

    void PopulateSpeechRateMenu()
    {
        _speechRateMenu.Items.Clear();
        foreach (var (label, rate) in new[] { ("0.8x（较慢）", "-20%"), ("1.0x（默认）", "+0%"), ("1.25x（较快）", "+25%"), ("1.5x（快速）", "+50%") })
        {
            var item = new MenuFlyoutItem { Text = label };
            string targetRate = rate;
            item.Click += (_, _) =>
            {
                try
                {
                    string repo = AxionBox.Core.Config.RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                    using var doc = System.Text.Json.JsonDocument.Parse(AxionBox.Core.Ops.PreferencesBridgeService.GetSnapshotJson(repo));
                    string rev = doc.RootElement.GetProperty("revision").GetString() ?? "";
                    AxionBox.Core.Ops.PreferencesBridgeService.ApplyRequestJson(repo, new
                    {
                        revision = rev,
                        changes = new { tts = new { rate = targetRate } }
                    });
                }
                catch { }
            };
            _speechRateMenu.Items.Add(item);
        }
    }

    void PopulateAiMenu()
    {
        _aiMenu.Items.Clear();
        string repo = AxionBox.Core.Config.RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
        IReadOnlyList<AxionBox.Core.Translate.AiPromptPreset> presets;
        try { presets = new AxionBox.Core.Translate.TranslationEngine(repo).GetAiPromptPresets(); }
        catch { return; }

        foreach (var preset in presets)
        {
            var aiItem = new MenuFlyoutItem { Text = preset.Label };
            string actionKey = preset.Id;
            aiItem.Click += (_, _) => AiActionRequested?.Invoke(this, actionKey);
            _aiMenu.Items.Add(aiItem);
        }
        _aiMenu.Items.Add(new MenuFlyoutSeparator());
        var followUpItem = new MenuFlyoutItem { Text = "继续追问…", IsEnabled = _source.Ok };
        followUpItem.Click += (_, _) =>
        {
            SetPinned(true);
            PinChanged?.Invoke(this, EventArgs.Empty);
            _followUpBar.Visibility = Visibility.Visible;
            _followUpInput.Focus(FocusState.Programmatic);
        };
        _aiMenu.Items.Add(followUpItem);
        if (_followUpBar?.Visibility == Visibility.Visible)
        {
            var resetFollowUp = new MenuFlyoutItem { Text = "清空追问上下文" };
            resetFollowUp.Click += (_, _) =>
            {
                _followUpInput.Text = "";
                ResetFollowUpRequested?.Invoke(this, EventArgs.Empty);
            };
            _aiMenu.Items.Add(resetFollowUp);
        }
    }

    void SubmitFollowUp()
    {
        string question = (_followUpInput.Text ?? "").Trim();
        if (string.IsNullOrEmpty(question)) return;
        _followUpInput.Text = "";
        FollowUpSubmitted?.Invoke(this, question);
    }

    void PopulateHistoryMenu()
    {
        _historyMenu.Items.Clear();
        var store = AxionBox.Core.Translate.TranslationHistoryService.Load();
        var toggle = new ToggleMenuFlyoutItem
        {
            Text = "记录本地历史（默认关闭）",
            IsChecked = store.Enabled
        };
        toggle.Click += (_, _) =>
        {
            try { AxionBox.Core.Translate.TranslationHistoryService.SetEnabled(toggle.IsChecked); }
            catch { }
        };
        _historyMenu.Items.Add(toggle);

        if (_source.Ok && _result.Ok)
        {
            var favCurrent = new MenuFlyoutItem { Text = "★ 收藏当前翻译" };
            favCurrent.Click += (_, _) =>
            {
                try
                {
                    if (!AxionBox.Core.Translate.TranslationHistoryService.IsEnabled())
                        AxionBox.Core.Translate.TranslationHistoryService.SetEnabled(true);
                    AxionBox.Core.Translate.TranslationHistoryService.TryRecord(_source.Text, _result.Text);
                    var latest = AxionBox.Core.Translate.TranslationHistoryService.Load().Entries
                        .FirstOrDefault(e => e.Source == _source.Text.Trim() && e.Result == _result.Text.Trim());
                    if (latest != null && !latest.Favorite)
                        AxionBox.Core.Translate.TranslationHistoryService.ToggleFavorite(latest.Id);
                }
                catch { }
            };
            _historyMenu.Items.Add(favCurrent);
        }

        if (store.Entries.Count > 0)
        {
            _historyMenu.Items.Add(new MenuFlyoutSeparator());
            foreach (var entry in store.Entries.OrderByDescending(e => e.Favorite).Take(10))
            {
                string srcOneLine = entry.Source.Replace("\r", " ").Replace("\n", " ").Trim();
                if (srcOneLine.Length > 26) srcOneLine = srcOneLine[..26] + "…";
                var item = new MenuFlyoutItem { Text = (entry.Favorite ? "★ " : "") + srcOneLine };
                string s = entry.Source;
                string r = entry.Result;
                item.Click += (_, _) => HistoryEntrySelected?.Invoke(this, (s, r));
                _historyMenu.Items.Add(item);
            }
            _historyMenu.Items.Add(new MenuFlyoutSeparator());
            var clear = new MenuFlyoutItem { Text = "清空本地历史" };
            clear.Click += (_, _) =>
            {
                try { AxionBox.Core.Translate.TranslationHistoryService.Clear(); }
                catch { }
            };
            _historyMenu.Items.Add(clear);
        }
    }

    static void ApplyCopyButton(Button button, bool enabled, string label)
    {
        button.IsEnabled = enabled;
        string tip = enabled ? label : label + "（空）";
        ToolTipService.SetToolTip(button, tip);
        AutomationProperties.SetName(button, tip);
    }

    Button MakeCopyButton(string target, string label)
    {
        FrameworkElement glyph = BuildIcon(CopyGlyphXaml(), fallback: BuildCopyFallback());
        Button button = MakeChromeButton<Button>(glyph);
        button.Click += (_, _) => CopyRequested?.Invoke(this, target);
        ApplyCopyButton(button, enabled: false, label);
        return button;
    }

    static string CopyGlyphXaml()
    {
        // 复制：剪贴板。纸张空心圆角框，顶部夹子盖住纸张上沿，全程 1.32 stroke。
        return
            """
            <Path Data="M4.15,4.55 H11.85 C12.5,4.55 13.05,5.1 13.05,5.75 V12.7 C13.05,13.35 12.5,13.9 11.85,13.9 H4.15 C3.5,13.9 2.95,13.35 2.95,12.7 V5.75 C2.95,5.1 3.5,4.55 4.15,4.55 Z"
                  Fill="Transparent"
                  Stroke="{ThemeResource TextFillColorPrimaryBrush}"
                  StrokeThickness="1.32"
                  StrokeStartLineCap="Round"
                  StrokeEndLineCap="Round"
                  StrokeLineJoin="Round"/>
            <Path Data="M6.05,1.75 H9.95 C10.5,1.75 10.95,2.2 10.95,2.75 V5.15 H5.05 V2.75 C5.05,2.2 5.5,1.75 6.05,1.75 Z"
                  Fill="{ThemeResource ControlFillColorDefaultBrush}"
                  Stroke="{ThemeResource TextFillColorPrimaryBrush}"
                  StrokeThickness="1.32"
                  StrokeStartLineCap="Round"
                  StrokeEndLineCap="Round"
                  StrokeLineJoin="Round"/>
            <Path Data="M6.7,3.15 H9.3"
                  Fill="Transparent"
                  Stroke="{ThemeResource TextFillColorPrimaryBrush}"
                  StrokeThickness="1.32"
                  StrokeStartLineCap="Round"
                  StrokeEndLineCap="Round"/>
            """;
    }

    static FrameworkElement BuildCopyFallback()
    {
        // fallback 跟 XAML 同一套：纸张空心，夹子白底挡住纸张上沿。
        var paper = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry("M4.15,4.55 H11.85 C12.5,4.55 13.05,5.1 13.05,5.75 V12.7 C13.05,13.35 12.5,13.9 11.85,13.9 H4.15 C3.5,13.9 2.95,13.35 2.95,12.7 V5.75 C2.95,5.1 3.5,4.55 4.15,4.55 Z")
        };
        StyleStroke(paper);

        var clip = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry("M6.05,1.75 H9.95 C10.5,1.75 10.95,2.2 10.95,2.75 V5.15 H5.05 V2.75 C5.05,2.2 5.5,1.75 6.05,1.75 Z")
        };
        StyleStroke(clip);
        // StyleStroke 会把 Fill 清成透明，这里再盖一层白，挡住纸张上沿。
        clip.Fill = new SolidColorBrush(Microsoft.UI.Colors.White);

        var clipBar = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry("M6.7,3.15 H9.3")
        };
        StyleStroke(clipBar);
        return WrapIcon(paper, clip, clipBar);
    }

    static bool IsInside(FrameworkElement root, DependencyObject? node)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, root))
                return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>
    /// 标题栏「翻译」。12 DIP + 次级前景，失败才退回默认前景。
    /// </summary>
    static TextBlock BuildCaptionTitle(string text)
    {
        const string xaml =
            """
            <TextBlock xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                       VerticalAlignment="Center"
                       IsHitTestVisible="False"
                       Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
            """;
        try
        {
            if (XamlReader.Load(xaml) is TextBlock title)
            {
                title.Text = text;
                title.FontSize = CaptionFontDip;
                return title;
            }
        }
        catch (Exception ex)
        {
            HudLog.Line("translation-caption-xaml-failed=" + ex.GetType().Name + " " + ex.Message);
        }

        return new TextBlock
        {
            Text = text,
            FontSize = CaptionFontDip,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
    }

    /// <summary>
    /// 原文 / 译文之间那条线。优先 DividerStrokeColorDefaultBrush，失败才退回半透明灰。
    /// 不要再手写 Gray。
    /// </summary>
    static FrameworkElement BuildDivider()
    {
        const string xaml =
            """
            <Border xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    Height="1"
                    Margin="12,0,12,0"
                    Background="{ThemeResource DividerStrokeColorDefaultBrush}"/>
            """;
        try
        {
            if (XamlReader.Load(xaml) is FrameworkElement divider)
                return divider;
        }
        catch (Exception ex)
        {
            HudLog.Line("translation-divider-xaml-failed=" + ex.GetType().Name + " " + ex.Message);
        }

        return new Border
        {
            Height = 1,
            Opacity = 0.25,
            Margin = new Thickness(12, 0, 12, 0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Gray)
        };
    }

    static TextBlock BuildBody(string text)
    {
        var block = new TextBlock
        {
            TextWrapping = TextWrapping.WrapWholeWords,
            IsTextSelectionEnabled = true
        };
        ApplyBody(block, ok: false, text);
        return block;
    }

    /// <summary>
    /// 真文案不透明；空占位降低透明度，避免看起来像已经译完。
    /// </summary>
    static void ApplyBody(TextBlock block, bool ok, string text)
    {
        block.Text = text;
        block.Opacity = ok ? 1 : 0.55;
        block.IsTextSelectionEnabled = ok;
    }

    static string PinGlyphXaml(bool pinned)
    {
        // 标准图钉：圆头 + 两侧斜肩 + 横档 + 竖针。已钉走白色，压在选中实心按钮上。
        string stroke = pinned ? "White" : "{ThemeResource TextFillColorPrimaryBrush}";
        return
            $"""
            <Path Data="M6.15,3.15 C6.15,2.55 6.7,2.15 7.25,2.15 H8.75 C9.3,2.15 9.85,2.55 9.85,3.15 V5.55 L11.55,7.55 C11.8,7.85 11.55,8.35 11.15,8.35 H4.85 C4.45,8.35 4.2,7.85 4.45,7.55 L6.15,5.55 Z"
                  Fill="Transparent"
                  Stroke="{stroke}"
                  StrokeThickness="1.32"
                  StrokeStartLineCap="Round"
                  StrokeEndLineCap="Round"
                  StrokeLineJoin="Round"/>
            <Path Data="M4.55,8.35 H11.45"
                  Fill="Transparent"
                  Stroke="{stroke}"
                  StrokeThickness="1.32"
                  StrokeStartLineCap="Round"
                  StrokeEndLineCap="Round"/>
            <Path Data="M8,8.35 V13.7"
                  Fill="Transparent"
                  Stroke="{stroke}"
                  StrokeThickness="1.32"
                  StrokeStartLineCap="Round"
                  StrokeEndLineCap="Round"/>
            """;
    }

    static T MakeChromeButton<T>(UIElement glyph) where T : ButtonBase, new()
    {
        return new T
        {
            Content = glyph,
            Width = ButtonDip,
            Height = ButtonDip,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
    }

    /// <summary>
    /// 优先 XamlReader + ThemeResource；失败就退到手写 Path，颜色跟系统前景。
    /// </summary>
    static FrameworkElement BuildIcon(string canvasChildrenXaml, FrameworkElement fallback)
    {
        string xaml =
            """
            <Viewbox xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                     Width="16" Height="16"
                     HorizontalAlignment="Center"
                     VerticalAlignment="Center">
              <Canvas Width="16" Height="16">
            """
            + canvasChildrenXaml
            + """
              </Canvas>
            </Viewbox>
            """;
        try
        {
            if (XamlReader.Load(xaml) is FrameworkElement icon)
                return icon;
        }
        catch (Exception ex)
        {
            HudLog.Line("translation-icon-xaml-failed=" + ex.GetType().Name + " " + ex.Message);
        }
        return fallback;
    }

    static FrameworkElement BuildPinFallback(bool pinned)
    {
        var brush = new SolidColorBrush(pinned ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black);
        var head = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry("M6.15,3.15 C6.15,2.55 6.7,2.15 7.25,2.15 H8.75 C9.3,2.15 9.85,2.55 9.85,3.15 V5.55 L11.55,7.55 C11.8,7.85 11.55,8.35 11.15,8.35 H4.85 C4.45,8.35 4.2,7.85 4.45,7.55 L6.15,5.55 Z")
        };
        StyleStroke(head, brush);

        var bar = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry("M4.55,8.35 H11.45")
        };
        StyleStroke(bar, brush);

        var shaft = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry("M8,8.35 V13.7")
        };
        StyleStroke(shaft, brush);

        return WrapIcon(head, bar, shaft);
    }

    static FrameworkElement BuildCloseFallback()
    {
        var a = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry("M4.2,4.2 L11.8,11.8")
        };
        StyleStroke(a);
        var b = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = ParseGeometry("M11.8,4.2 L4.2,11.8")
        };
        StyleStroke(b);
        return WrapIcon(a, b);
    }

    static Viewbox WrapIcon(params UIElement[] children)
    {
        var canvas = new Canvas { Width = IconDip, Height = IconDip };
        foreach (UIElement child in children)
            canvas.Children.Add(child);
        return new Viewbox
        {
            Width = IconDip,
            Height = IconDip,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = canvas
        };
    }

    static void StyleStroke(Shape shape, Brush? stroke = null)
    {
        shape.Fill = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        shape.Stroke = stroke ?? new SolidColorBrush(Microsoft.UI.Colors.Black);
        shape.StrokeThickness = StrokeDip;
        shape.StrokeStartLineCap = PenLineCap.Round;
        shape.StrokeEndLineCap = PenLineCap.Round;
        shape.StrokeLineJoin = PenLineJoin.Round;
    }

    static Geometry ParseGeometry(string data)
    {
        return (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data);
    }
}
