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

internal sealed partial class AxionBoxSettingsWindow
{
    void Edited(string page)
    {
        if (_suppress || _closed) return;
        _pending.Add(page); if (page == _module) UpdateDefault();
        if (_readOnlyProbe) return;
        _status.Text = "等待自动保存…"; _debounce.Stop(); _debounce.Start();
    }
    void UpdateDefault()
    {
        bool differs = (_moduleValues.TryGetValue(_module, out bool enabled) && !enabled)
            || _controlForms.GetValueOrDefault(_module)?.IsNonDefault == true
            || _preferenceForms.GetValueOrDefault(_module)?.IsNonDefault == true
            || _moduleForms.GetValueOrDefault(_module)?.IsNonDefault == true;
        _restore.Visibility = differs ? Visibility.Visible : Visibility.Collapsed;
    }
    async Task RestoreDefaultsAsync()
    {
        string page = _module; _suppress = true;
        try
        {
            _controlForms.GetValueOrDefault(page)?.RestoreDefaults();
            if (_preferenceForms.TryGetValue(page, out var preferences)) { preferences.RestoreDefaults(); _resetPreferences[page] = ++_resetGeneration; }
            _moduleForms.GetValueOrDefault(page)?.RestoreDefaults();
            if (_moduleValues.ContainsKey(page)) _moduleValues[page] = true;
            RebuildModuleSwitch(); UpdateDefault(); _defaultsPreviewed = true;
        }
        catch (Exception error)
        {
            HudLog.Line("settings-restore-error kind=" + error.GetType().Name);
            ShowError("恢复默认失败，请重试。");
            return;
        }
        finally { _suppress = false; }
        Edited(page); if (!_readOnlyProbe) await FlushAsync();
    }
    internal Task PreviewDefaultsAsync() => RestoreDefaultsAsync();
    string PageLabel(string page) => _navigation.MenuItems.OfType<NavigationViewItem>().Single(item => (string)item.Tag == page).Content.ToString()!;
    void ShowError(string message, string? page = null)
    {
        _status.Text = _pending.Count > 0 ? "有更改尚未保存。" : "操作未完成。";
        _errorPage = page; _error.Message = page == null ? message : PageLabel(page) + "：" + message;
        _recover.Visibility = page == null ? Visibility.Collapsed : Visibility.Visible;
        _recover.Content = page == _module ? "丢弃此页输入并重读" : "查看" + (page == null ? "" : PageLabel(page));
        _error.IsOpen = true;
    }
    void PresentSaveErrors()
    {
        string? page = _saveErrors.ContainsKey(_module) ? _module : _saveErrors.Keys.FirstOrDefault();
        if (page != null) ShowError(_saveErrors[page], page);
    }
    async Task RecoverAsync()
    {
        string? page = _errorPage;
        if (page == null || _closed) return;
        _recover.IsEnabled = false;
        try
        {
            if (page != _module) { SelectModule(page); await _moduleLoad; }
            else await RereadAsync(page);
        }
        catch { if (!_closed) ShowError("重新读取失败，当前输入已保留。请检查本地配置后重试。", page); }
        finally { _recover.IsEnabled = true; }
    }
    void RetargetControls(string oldRevision, string current)
    {
        foreach (var form in _controlForms.Values) form.RetargetOwnRevision(oldRevision, current);
        foreach (string page in _moduleRevisions.Keys.ToArray()) if (_moduleRevisions[page] == oldRevision) _moduleRevisions[page] = current;
        if (_controlsRevision == oldRevision) _controlsRevision = current;
    }
    void RetargetTranslation(string oldRevision, string current)
    { _moduleForms.GetValueOrDefault("translate")?.RetargetRevision(oldRevision, current); _credentials?.RetargetRevision(oldRevision, current); }

    async Task ClearCredentialAsync(string provider)
    {
        if (_credentials == null) return;
        await _writer.WaitAsync(_lifetime.Token);
        try
        {
            string previous = _credentials.Revision;
            var req = JsonSerializer.SerializeToElement(new { provider, revision = previous, clear = true });
            var data = await PreferencesBridge.RunCredentialsAsync(req, _lifetime.Token);
            _suppress = true;
            try { _credentials.AcceptCleared(data, provider); } finally { _suppress = false; }
            RetargetTranslation(previous, _credentials.Revision);
            _error.IsOpen = false;
        }
        catch (Exception ex)
        {
            _error.Message = CredentialMessage(ex.Message) ?? ("清除密钥失败：" + ex.Message);
            _error.IsOpen = true;
        }
        finally { _writer.Release(); }
    }
    static bool HasChanges(object request) => JsonSerializer.SerializeToElement(request).GetProperty("changes").EnumerateObject().Any();
    static string? CredentialMessage(string code) => code switch
    {
        "invalid_credentials_pair" => "此服务的 ID 和 Secret 需同时填写，请补全后重试。",
        "invalid_credentials" => "密钥格式无效，请检查后重新输入。",
        _ => null,
    };

    async Task<bool> FlushAsync()
    {
        if (_readOnlyProbe || _closed) return true;
        await _writer.WaitAsync();
        bool success = true;
        try
        {
            // Nothing to commit: keep the current status and skip the reload refresh.
            if (_pending.Count == 0) return true;
            _status.Text = "正在保存…";
            foreach (string page in _pending.ToArray())
            {
                _pending.Remove(page);
                try { await SavePageAsync(page); _saveErrors.Remove(page); }
                catch (OperationCanceledException) when (_closed)
                {
                    return false;
                }
                catch (Exception error)
                {
                    _pending.Add(page); success = false;
                    bool invalid = _moduleForms.GetValueOrDefault(page)?.ShowValidation(error.Message) == true;
                    string? conflict = _controlForms.GetValueOrDefault(page)?.ConflictMessage(error.Message)
                        ?? _controlForms.GetValueOrDefault("hotkeys")?.ConflictMessage(error.Message);
                    _saveErrors[page] = conflict ?? CredentialMessage(error.Message) ?? (error.Message == "settings_changed_reload" ? "配置已被其他窗口修改，当前输入已保留。可重新读取此页后修改。"
                        : error.Message == "protected_config_manual" ? "目标配置文件受保护或只读，无法自动保存，请检查权限后手动修改。"
                        : invalid ? "请修正标记的字段，修正后自动保存。" : "自动保存失败，当前输入已保留。请检查配置格式和目录写入权限。");
                    HudLog.Line("settings-autosave=failed page=" + page + " kind=" + error.GetType().Name);
                }
            }
            if (success) { _status.Text = _pending.Count == 0 ? "已自动保存。" : "等待自动保存…"; _error.IsOpen = false; }
            PresentSaveErrors();
            UpdateDefault(); await RefreshReloadAsync();
        }
        finally { _writer.Release(); }
        return success;
    }
    async Task<bool> FlushBeforeActionAsync()
    {
        if (_readOnlyProbe || _closed) return true;
        _saveActions++; _navigation.IsEnabled = false;
        try
        {
            // A helper saves a snapshot. Editor callbacks already in flight may enqueue
            // a newer draft while awaiting it; close/reload must include those drafts.
            do { if (!await FlushAsync()) return false; } while (!_closed && _pending.Count > 0);
            return true;
        }
        finally { if (--_saveActions == 0 && !_closed) _navigation.IsEnabled = true; }
    }
    async Task SavePageAsync(string page)
    {
        if (_moduleValues.TryGetValue(page, out bool enabled) && enabled != _moduleOriginals[page])
        {
            string previous = _moduleRevisions[page];
            var data = await PreferencesBridge.RunControlsAsync(new { revision = previous, changes = new Dictionary<string, object> { ["module_" + page + "_enabled"] = enabled } }, _lifetime.Token);
            _moduleOriginals[page] = enabled; RetargetControls(previous, data.GetProperty("revision").GetString()!); _controlsChanged?.Invoke();
        }
        if (_controlForms.TryGetValue(page, out var controls) && controls.HasChanges)
        {
            string previous = controls.Revision; var data = await PreferencesBridge.RunControlsAsync(controls.ReadRequest(), _lifetime.Token);
            RetargetControls(previous, data.GetProperty("revision").GetString()!); controls.AcceptCommitted(data); _controlsChanged?.Invoke();
        }
        if (_preferenceForms.TryGetValue(page, out var prefs) && (prefs.HasChanges || _resetPreferences.ContainsKey(page)))
        {
            bool reset = _resetPreferences.TryGetValue(page, out long generation);
            object request = prefs.ReadRequest(reset) ?? throw new InvalidOperationException("invalid_field");
            string previous = prefs.Revision; var data = await PreferencesBridge.RunAsync(request, _lifetime.Token);
            _suppress = true; try { prefs.AcceptCommitted(data); } finally { _suppress = false; }
            foreach (var form in _preferenceForms.Values) form.RetargetRevision(previous, prefs.Revision);
            if (reset && _resetPreferences.GetValueOrDefault(page) == generation) _resetPreferences.Remove(page);
        }
        if (_moduleForms.TryGetValue(page, out var config) && config.HasChanges)
        {
            object request = config.ReadRequest() ?? throw new InvalidOperationException("invalid_field");
            if (HasChanges(request))
            {
                string previous = config.Revision; var data = await PreferencesBridge.RunConfigurationAsync(page, request, _lifetime.Token);
                config.AcceptCommitted(data); if (page == "translate") RetargetTranslation(previous, config.Revision);
            }
            else config.AcceptUnchanged();
        }
        if (page == "translate" && _credentials != null)
            foreach (string provider in _credentials.DirtyProviders)
            {
                var request = JsonSerializer.SerializeToElement(_credentials.ReadRequest(provider)); string previous = _credentials.Revision;
                var data = await PreferencesBridge.RunCredentialsAsync(request, _lifetime.Token);
                _suppress = true; try { _credentials.AcceptCommitted(data, request); } finally { _suppress = false; }
                RetargetTranslation(previous, _credentials.Revision);
            }
    }
    async Task RereadAsync(string page)
    {
        PrefetchedPageData prefetched;
        await _writer.WaitAsync();
        try
        {
            // Read first in parallel and reuse the fetched snapshots in SwitchModuleAsync.
            var controlsTask = PreferencesBridge.RunControlsAsync(null, _lifetime.Token);
            Task<JsonElement>? cfgTask = page is not ("general" or "hotkeys")
                ? PreferencesBridge.RunConfigurationAsync(page, null, _lifetime.Token) : null;
            Task<JsonElement>? prefTask = page is "translate" or "tts"
                ? PreferencesBridge.RunAsync(null, _lifetime.Token) : null;
            Task<JsonElement>? credTask = page == "translate"
                ? PreferencesBridge.RunCredentialsAsync(null, _lifetime.Token) : null;

            var allTasks = new List<Task> { controlsTask };
            if (cfgTask != null) allTasks.Add(cfgTask);
            if (prefTask != null) allTasks.Add(prefTask);
            if (credTask != null) allTasks.Add(credTask);
            await Task.WhenAll(allTasks);

            var data = await controlsTask;
            prefetched = new PrefetchedPageData(
                Controls: data,
                Config: cfgTask != null ? await cfgTask : null,
                Preferences: prefTask != null ? await prefTask : null,
                Credentials: credTask != null ? await credTask : null);

            if (_moduleValues.ContainsKey(page))
            {
                _moduleValues[page] = _moduleOriginals[page] = data.GetProperty("values").GetProperty("module_" + page + "_enabled").GetBoolean();
                _moduleRevisions[page] = data.GetProperty("revision").GetString()!;
            }
            _pending.Remove(page); _saveErrors.Remove(page); _resetPreferences.Remove(page); _pages.Remove(page); _moduleForms.Remove(page);
            _preferenceForms.Remove(page); _controlForms.Remove(page); if (page == "translate") _credentials = null;
        }
        finally { _writer.Release(); }
        if (_module == page) await SwitchModuleAsync(prefetched);
    }
    async Task RefreshReloadAsync()
    {
        // One snapshot at a time to avoid overlapping reload status reads.
        if (_closed || _reloadRefreshing) return;
        _reloadRefreshing = true;
        try
        {
            var data = await PreferencesBridge.RunReloadAsync(null, _lifetime.Token);
            var pending = data.GetProperty("pending").EnumerateArray().ToArray();
            _reload.Visibility = pending.Length > 0 || _reloading ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(_reload, "重新应用：" + string.Join("、", pending.Select(item => item.GetProperty("label").GetString())));
            if (_reloading)
            {
                var result = data.GetProperty("result");
                if (result.TryGetProperty("id", out var id) && id.GetString() == _reloadId && result.GetProperty("status").GetString() == "completed")
                {
                    _reloading = false; _reloadPoll.Stop(); _reload.IsEnabled = true; _reload.Content = "重载";
                    _reload.Visibility = pending.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                    _reloadCompletion?.TrySetResult(result.Clone());
                    if (result.GetProperty("failed").GetString()?.Length > 0) ShowError("部分功能未能重载，已保留待重载状态。请确认功能已启用且任务属于当前仓库。");
                    else _status.Text = "重载完成。";
                }
                else if (DateTime.UtcNow - _reloadStarted > TimeSpan.FromSeconds(150))
                { _reloading = false; _reloadPoll.Stop(); _reload.IsEnabled = true; _reload.Content = "重载"; _reloadCompletion?.TrySetException(new InvalidOperationException("reload_timeout")); ShowError("重载未完成，请确认工具箱 AHK 主进程正在运行后重试。"); }
            }
        }
        catch { if (_reloading) _status.Text = "正在等待重载结果…"; }
        finally { _reloadRefreshing = false; }
    }
    async Task ApplyReloadAsync()
    {
        try { await StartReloadAsync(null); }
        catch (Exception error)
        {
            if (error.Message == "settings_not_saved") PresentSaveErrors();
            else ShowError(MaintenanceSettingsForm.ErrorText(error.Message));
        }
    }
    async Task<JsonElement> RunMaintenanceReloadAsync(string module)
    {
        if (module is not ("power" or "theme" or "rgb")) throw new InvalidOperationException("invalid_module");
        if (!await StartReloadAsync(new[] { module })) throw new InvalidOperationException("settings_unavailable");
        return await _reloadCompletion!.Task.WaitAsync(TimeSpan.FromSeconds(160), _lifetime.Token);
    }
    async Task<bool> StartReloadAsync(string[]? modules)
    {
        if (_readOnlyProbe) return false;
        if (_reloading || _startingReload) throw new InvalidOperationException("reload_busy");
        _startingReload = true;
        try
        {
            if (!await FlushBeforeActionAsync()) throw new InvalidOperationException("settings_not_saved");
            object request = modules == null ? new { action = "reload" } : new { action = "reload", modules };
            var result = await PreferencesBridge.RunReloadAsync(request, _lifetime.Token);
            _reloadId = result.GetProperty("id").GetString()!;
            if (_reloadId.Length == 0) return false;
            _reloadCompletion = new TaskCompletionSource<JsonElement>();
            _reloading = true; _reloadStarted = DateTime.UtcNow; _reload.IsEnabled = false; _reload.Visibility = Visibility.Visible;
            _reload.Content = "重载中…"; _reloadPoll.Start();
            return true;
        }
        finally { _startingReload = false; }
    }
    async Task CloseAfterSaveAsync()
    {
        _closing = true; _debounce.Stop();
        try
        {
            if (!await FlushBeforeActionAsync())
            {
                var dialog = new ContentDialog { XamlRoot = ((FrameworkElement)Content).XamlRoot, Title = "仍有设置未保存",
                    Content = "保存失败。保留窗口可继续修正，或放弃未保存的输入并关闭。", PrimaryButtonText = "继续编辑", SecondaryButtonText = "放弃并关闭" };
                if (await dialog.ShowAsync() != ContentDialogResult.Secondary) return;
            }
            _allowClose = true; Close();
        }
        finally { _closing = false; }
    }
    internal void CloseForShutdown() { _allowClose = true; Close(); }
    public new void Close()
    {
        if (_allowClose || _readOnlyProbe) base.Close();
        else if (!_closing) _ = CloseAfterSaveAsync();
    }
}
