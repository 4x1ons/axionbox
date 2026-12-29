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
    void ApplySource(string textSource, string payload)
    {
        CancelPendingAi();
        NotifyAction(2);
        ResetActions();
        _followUpTurns.Clear();
        TranslationSource.Result source = TranslationSource.Resolve(textSource, payload, _hwnd);
        // 换原文时默认打回 Empty 译文，不能沿用上一次 RESULT。
        _source = source;
        _result = TranslationResult.Empty();
        _content.SetSource(source);
        HudLog.Line("translation-text source=" + source.SourceToken
            + " ok=" + source.Ok
            + " chars=" + source.CharCount
            + " requested=" + (textSource ?? ""));
        HudLog.Line("translation-result source=empty ok=False chars=0 requested=reset-on-text");
    }

    void ApplyResult(string resultSource, string payload)
    {
        TranslationResult.Result result = TranslationResult.Resolve(resultSource, payload);
        _result = result;
        _content.SetResult(result);
        if (_source.Ok && result.Ok)
        {
            try { AxionBox.Core.Translate.TranslationHistoryService.TryRecord(_source.Text, result.Text); }
            catch { }
        }
        HudLog.Line("translation-result source=" + result.SourceToken
            + " ok=" + result.Ok
            + " chars=" + result.CharCount
            + " requested=" + (resultSource ?? ""));
    }

    void ExportCurrentMarkdown()
    {
        if (!_source.Ok || !_result.Ok) return;
        try
        {
            string filePath = AxionBox.Core.Translate.TranslationHistoryService.ExportMarkdownFile(_source.Text, _result.Text);
            AxionBox.Core.SystemInfra.ShellExplorerService.RevealInExplorer(filePath);
            AxionBox.Core.SystemInfra.ToastService.Show("已导出翻译对照", Path.GetFileName(filePath));
            HudLog.Line("translation-export ok=True");
        }
        catch (Exception ex)
        {
            AxionBox.Core.SystemInfra.ToastService.Show("导出翻译失败", ex.GetType().Name);
            HudLog.Line("translation-export ok=False err=" + ex.GetType().Name);
        }
    }

    void LoadHistoryPair(string sourceText, string resultText)
    {
        CancelPendingAi();
        _followUpTurns.Clear();
        _source = TranslationSource.FromExplicit(sourceText);
        _result = TranslationResult.FromExplicit(resultText);
        _content.SetSource(_source, keepResult: true);
        _content.SetResult(_result);
        HudLog.Line("translation-history-loaded chars=" + _result.CharCount);
    }

    void CancelPendingAi()
    {
        Interlocked.Increment(ref _aiGeneration);
        var prev = Interlocked.Exchange(ref _aiCts, null);
        if (prev != null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }
    }

    async Task RunAiActionAsync(string action)
    {
        if (!_source.Ok || string.IsNullOrWhiteSpace(_source.DisplayText)) return;
        string sourceText = _source.DisplayText;
        CancelPendingAi();
        _followUpTurns.Clear();
        long gen = Volatile.Read(ref _aiGeneration);
        var cts = new CancellationTokenSource();
        _aiCts = cts;
        CancellationToken ct = cts.Token;

        _content.SetResult(TranslationResult.FromExplicit("AI 处理中…"));
        long lastUiTick = 0;
        try
        {
            string repo = AxionBox.Core.Config.RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var engine = new AxionBox.Core.Translate.TranslationEngine(repo);
            var (ok, text) = await Task.Run(() => engine.StreamPromptActionAsync(
                sourceText,
                action,
                partial =>
                {
                    if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
                    long now = Environment.TickCount64;
                    long prev = Volatile.Read(ref lastUiTick);
                    if (now - prev < 40) return;
                    Volatile.Write(ref lastUiTick, now);
                    string snapshot = partial;
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
                        _content.SetResult(TranslationResult.FromExplicit(snapshot + " ▍"));
                    });
                },
                ct), ct);
            if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
                _result = ok ? TranslationResult.FromExplicit(text) : TranslationResult.Error(text);
                _content.SetResult(_result);
                HudLog.Line("translation-ai-action=" + action + " ok=" + ok + " chars=" + _result.CharCount);
            });
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer AI request, source change, or panel hide/dispose.
        }
        catch (Exception ex)
        {
            if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
                _result = TranslationResult.Error("AI 请求失败：" + ex.GetType().Name);
                _content.SetResult(_result);
            });
        }
    }

    async Task RunFollowUpAsync(string question)
    {
        if (!_source.Ok || string.IsNullOrWhiteSpace(question)) return;
        string sourceText = _source.DisplayText;
        string previousResult = _result.Ok ? _result.DisplayText : "";
        var priorSnapshot = _followUpTurns.ToList();
        CancelPendingAi();
        long gen = Volatile.Read(ref _aiGeneration);
        var cts = new CancellationTokenSource();
        _aiCts = cts;
        CancellationToken ct = cts.Token;

        int nextTurn = (_followUpTurns.Count / 2) + 1;
        _content.SetFollowUpStatus(nextTurn, busy: true);
        _content.SetResult(TranslationResult.FromExplicit("AI 追问处理中…"));
        long lastUiTick = 0;
        try
        {
            string repo = AxionBox.Core.Config.RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var engine = new AxionBox.Core.Translate.TranslationEngine(repo);
            var (ok, text) = await Task.Run(() => engine.StreamFollowUpAsync(
                sourceText,
                previousResult,
                question,
                partial =>
                {
                    if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
                    long now = Environment.TickCount64;
                    long prev = Volatile.Read(ref lastUiTick);
                    if (now - prev < 40) return;
                    Volatile.Write(ref lastUiTick, now);
                    string snapshot = partial;
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
                        _content.SetResult(TranslationResult.FromExplicit(snapshot + " ▍"));
                    });
                },
                ct,
                priorSnapshot), ct);
            if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
                if (ok)
                {
                    _followUpTurns.Add(("user", question));
                    _followUpTurns.Add(("assistant", text));
                    while (_followUpTurns.Count > 8)
                        _followUpTurns.RemoveAt(0);
                    _content.SetFollowUpStatus(_followUpTurns.Count / 2, busy: false);
                }
                else
                {
                    _content.SetFollowUpStatus(0, busy: false);
                }
                _result = ok ? TranslationResult.FromExplicit(text) : TranslationResult.Error(text);
                _content.SetResult(_result);
                HudLog.Line("translation-ai-followup ok=" + ok + " chars=" + _result.CharCount + " turns=" + (_followUpTurns.Count / 2));
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (_closing || _disposed || gen != Volatile.Read(ref _aiGeneration)) return;
                _result = TranslationResult.Error("AI 追问失败：" + ex.GetType().Name);
                _content.SetResult(_result);
            });
        }
    }

}
