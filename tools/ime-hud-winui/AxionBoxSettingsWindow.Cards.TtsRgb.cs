using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AxionBox.Core.Config;
using AxionBox.Core.Ops;
using AxionBox.Core.Rgb;
using AxionBox.Core.SystemInfra;
using AxionBox.Core.Theme;
using AxionBox.Core.Translate;
using AxionBox.Core.Tts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace AxionBox.ImeHudWinUi;

internal sealed partial class AxionBoxSettingsWindow
{
    static string ResolveTtsProfilePython(string ttsDir)
    {
        try
        {
            string norm = Path.GetFullPath(ttsDir).TrimEnd('\\', '/').ToLowerInvariant();
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm))).ToLowerInvariant()[..16];
            string profileDir = Path.Combine(RepoLocator.GetLocalAppDataRoot(), "tts-runtimes", hash);
            string readyFile = Path.Combine(profileDir, ".ready.txt");
            string exe = Path.Combine(profileDir, "Scripts", "python.exe");
            if (File.Exists(exe) && File.Exists(readyFile)
                && string.Equals(File.ReadAllText(readyFile, Encoding.UTF8).Trim(), norm, StringComparison.OrdinalIgnoreCase))
                return exe;
        }
        catch { }
        return "";
    }

    static string GetSherpaWorkerStatePath(string repo)
    {
        string modelDir = Path.GetFullPath(Path.Combine(repo, "tools", "tts", "models", "sherpa"));
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(modelDir.ToLowerInvariant()))).ToLowerInvariant()[..16];
        return Path.Combine(RepoLocator.GetLocalAppDataRoot(), $"sherpa-worker-{key}.json");
    }

    static (bool Running, int Pid, int Port, string Token) ReadSherpaWorkerState(string repo)
    {
        try
        {
            string stateFile = GetSherpaWorkerStatePath(repo);
            if (!File.Exists(stateFile)) return (false, 0, 0, "");
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(stateFile, 8192));
            var root = doc.RootElement;
            int pid = root.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int p) ? p : 0;
            int port = root.TryGetProperty("port", out var portEl) && portEl.TryGetInt32(out int pt) ? pt : 0;
            string token = root.TryGetProperty("token", out var tokEl) && tokEl.ValueKind == JsonValueKind.String ? tokEl.GetString() ?? "" : "";
            if (pid <= 0 || port <= 0 || string.IsNullOrEmpty(token)) return (false, 0, 0, "");
            var (st, _) = ProcessIdentity.TryGetCreationFileTime(pid);
            return (st == ProcessIdentity.QueryResult.Alive, pid, port, token);
        }
        catch { return (false, 0, 0, ""); }
    }

    StackPanel CreateTtsSherpaStatusCard()
    {
        var statusText = SettingsUi.Hint("正在检测离线神经语音状态…");
        var cacheText = SettingsUi.Hint("原生音频缓存：检测中…");
        var pathHint = SettingsUi.Hint("模型目录：tools\\tts\\models\\sherpa（运行 python tools\\tts\\manage-sherpa-models.py --check 查看缺失项）");
        var feedback = SettingsUi.Hint("");
        feedback.Visibility = Visibility.Collapsed;
        var previewZhBtn = new Button { Content = "试听中文" };
        var previewEnBtn = new Button { Content = "试听英文" };
        var winrtPreviewBtn = new Button { Content = "本机语音试听 (WinRT)" };
        var edgePreviewBtn = new Button { Content = "Edge Neural 试听" };
        var stopTtsBtn = new Button { Content = "停止朗读" };
        var clearCacheBtn = new Button { Content = "清理 TTS 缓存" };
        var shutdownBtn = new Button { Content = "释放预热" };
        var refreshBtn = new Button { Content = "刷新状态" };
        var openBtn = new Button { Content = "打开模型目录" };

        void SetFeedback(string msg)
        {
            feedback.Text = msg;
            feedback.Visibility = string.IsNullOrEmpty(msg) ? Visibility.Collapsed : Visibility.Visible;
        }

        void UpdateStatus()
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            var (pkg, models, modelDir) = AxionBoxDoctorService.GetSherpaTtsStatus(repo);
            var (running, pid, _, _) = ReadSherpaWorkerState(repo);
            string workerLabel = running ? $"运行中 (PID {pid})" : "未启动";
            statusText.Text = $"运行库：{(pkg ? "已安装" : "未安装")} · 模型文件：{(models ? "已就绪" : "待放置")} · 预热驻留：{workerLabel}";
            var cacheStats = WindowsNativeTtsService.GetAudioCacheStats();
            double mb = cacheStats.TotalBytes / (1024.0 * 1024.0);
            cacheText.Text = $"原生音频缓存：{cacheStats.FileCount} 个文件 · {mb:F2} MB";
            clearCacheBtn.IsEnabled = cacheStats.FileCount > 0;
            pathHint.Text = $"模型目录：{modelDir}（可运行 python tools\\tts\\manage-sherpa-models.py --check 检查或 --install-archive 安装）";
            shutdownBtn.IsEnabled = running;
        }

        async Task PreviewAsync(string label, string sampleText)
        {
            previewZhBtn.IsEnabled = previewEnBtn.IsEnabled = false;
            SetFeedback($"正在{label}…");
            try
            {
                await FlushBeforeActionAsync();
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                string script = Path.Combine(repo, "tools", "tts", "tts_player.py");
                string ttsDir = Path.Combine(repo, "tools", "tts");
                string pythonExe = ResolveTtsProfilePython(ttsDir);
                if (string.IsNullOrEmpty(pythonExe))
                {
                    string venvPy = Path.Combine(ttsDir, ".venv", "Scripts", "python.exe");
                    pythonExe = File.Exists(venvPy) ? venvPy : "python";
                }
                int exitCode = await Task.Run(() =>
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = pythonExe,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = repo,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true
                    };
                    psi.ArgumentList.Add(script);
                    psi.ArgumentList.Add("--text");
                    psi.ArgumentList.Add(sampleText);
                    using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动朗读进程");
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    var errTask = proc.StandardError.ReadToEndAsync();
                    if (!proc.WaitForExit(45000))
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        throw new TimeoutException("试听超时");
                    }
                    _ = outTask.Result;
                    _ = errTask.Result;
                    return proc.ExitCode;
                }, _lifetime.Token);
                SetFeedback(exitCode == 0 ? $"{label}完成。" : $"{label}失败（退出码 {exitCode}）。");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SetFeedback($"{label}失败：{ex.Message}"); }
            finally
            {
                previewZhBtn.IsEnabled = previewEnBtn.IsEnabled = true;
                UpdateStatus();
            }
        }

        previewZhBtn.Click += (_, _) => _ = PreviewAsync("试听中文", "你好，这是离线神经语音试听。");
        previewEnBtn.Click += (_, _) => _ = PreviewAsync("试听英文", "Hello, this is a Kokoro offline voice preview.");
        winrtPreviewBtn.Click += async (_, _) =>
        {
            winrtPreviewBtn.IsEnabled = false;
            SetFeedback("正在使用本机 WinRT 语音试听…");
            try
            {
                await FlushBeforeActionAsync();
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                using var player = new NativeTtsPlayer();
                await Task.Run(() => player.SpeakAsync(repo, "你好，这是 AxionBox 本机语音试听。", _lifetime.Token, engineOverride: "winrt"), _lifetime.Token);
                SetFeedback("本机语音试听完成。");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SetFeedback("本机语音试听失败：" + ex.Message); }
            finally { winrtPreviewBtn.IsEnabled = true; UpdateStatus(); }
        };
        edgePreviewBtn.Click += async (_, _) =>
        {
            edgePreviewBtn.IsEnabled = false;
            SetFeedback("正在使用 Edge Neural 语音试听…");
            try
            {
                await FlushBeforeActionAsync();
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                using var player = new NativeTtsPlayer();
                await Task.Run(() => player.SpeakAsync(repo, "你好，这是 AxionBox Edge 神经语音试听。", _lifetime.Token, engineOverride: "edge"), _lifetime.Token);
                SetFeedback("Edge Neural 语音试听完成。");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SetFeedback("Edge Neural 语音试听失败：" + ex.Message); }
            finally { edgePreviewBtn.IsEnabled = true; UpdateStatus(); }
        };
        stopTtsBtn.Click += (_, _) =>
        {
            WindowsNativeTtsService.StopPlayback();
            SetFeedback("已停止朗读。");
        };
        clearCacheBtn.Click += (_, _) =>
        {
            int deleted = WindowsNativeTtsService.ClearAudioCache();
            SetFeedback($"已清理 {deleted} 个原生 TTS 缓存文件。");
            UpdateStatus();
        };

        shutdownBtn.Click += async (_, _) =>
        {
            shutdownBtn.IsEnabled = false;
            try
            {
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                bool stopped = await Task.Run(() =>
                {
                    var (running, _, port, token) = ReadSherpaWorkerState(repo);
                    if (!running) return false;
                    using var client = new TcpClient();
                    var connect = client.ConnectAsync("127.0.0.1", port);
                    if (!connect.Wait(1000)) return false;
                    client.ReceiveTimeout = 2000;
                    client.SendTimeout = 2000;
                    using var stream = client.GetStream();
                    byte[] payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { op = "shutdown", token }) + "\n");
                    stream.Write(payload, 0, payload.Length);
                    stream.Flush();
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    string? reply = reader.ReadLine();
                    return !string.IsNullOrWhiteSpace(reply) && reply.Contains("\"ok\":true", StringComparison.OrdinalIgnoreCase);
                }, _lifetime.Token);
                SetFeedback(stopped ? "已释放离线语音预热进程。" : "当前无驻留的预热进程。");
                if (stopped) await Task.Delay(250, _lifetime.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SetFeedback("释放预热失败：" + ex.Message); }
            finally { UpdateStatus(); }
        };

        refreshBtn.Click += (_, _) => { SetFeedback(""); UpdateStatus(); };
        openBtn.Click += (_, _) =>
        {
            string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
            string modelDir = Path.Combine(repo, "tools", "tts", "models", "sherpa");
            try
            {
                Directory.CreateDirectory(modelDir);
                ShellExplorerService.OpenWithShell(modelDir);
            }
            catch (Exception ex)
            {
                SetFeedback("无法打开模型目录：" + ex.Message);
            }
        };

        UpdateStatus();
        var primaryRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        primaryRow.Children.Add(winrtPreviewBtn);
        primaryRow.Children.Add(edgePreviewBtn);
        primaryRow.Children.Add(stopTtsBtn);
        primaryRow.Children.Add(previewZhBtn);
        primaryRow.Children.Add(previewEnBtn);
        var utilRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        utilRow.Children.Add(clearCacheBtn);
        utilRow.Children.Add(shutdownBtn);
        utilRow.Children.Add(refreshBtn);
        utilRow.Children.Add(openBtn);
        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(new TextBlock { Text = "语音试听与离线神经语音（Sherpa-ONNX）", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        inner.Children.Add(statusText);
        inner.Children.Add(cacheText);
        inner.Children.Add(pathHint);
        inner.Children.Add(primaryRow);
        inner.Children.Add(utilRow);
        inner.Children.Add(feedback);
        return new StackPanel { Padding = new Thickness(24, 0, 24, 8), Children = { SettingsUi.Card(inner) } };
    }

    StackPanel CreateRgbStatusCard()
    {
        var statusText = SettingsUi.Hint("正在读取氛围灯状态…");
        var deviceText = SettingsUi.Hint("设备检测：点击「检测设备」按需探测（打开设置页不会主动连接硬件）。");
        var feedback = SettingsUi.Hint("");
        feedback.Visibility = Visibility.Collapsed;
        var toggleBtn = new Button { Content = "临时熄灯" };
        var detectBtn = new Button { Content = "检测设备" };
        var refreshBtn = new Button { Content = "刷新状态" };

        void SetFeedback(string msg)
        {
            feedback.Text = msg;
            feedback.Visibility = string.IsNullOrEmpty(msg) ? Visibility.Collapsed : Visibility.Visible;
        }

        void UpdateStatus()
        {
            try
            {
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                string json = new RgbAmbientService(repo).GetStatusJson();
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string backend = root.TryGetProperty("captureBackend", out var bEl) ? bEl.GetString() ?? "bitblt" : "bitblt";
                bool wgc = root.TryGetProperty("wgcSupported", out var wEl) && wEl.GetBoolean();
                bool disabled = root.TryGetProperty("lightsDisabled", out var dEl) && dEl.GetBoolean();
                bool busy = root.TryGetProperty("writerBusy", out var mEl) && mEl.GetBoolean();
                statusText.Text = $"抓屏后端：{backend} · WGC 支持：{(wgc ? "是" : "否")} · 灯光状态：{(disabled ? "已临时熄灯" : "已启用")} · 硬件锁：{(busy ? "运行中（占用）" : "空闲")}";
                toggleBtn.Content = disabled ? "恢复亮灯" : "临时熄灯";
            }
            catch (Exception ex)
            {
                statusText.Text = "无法读取氛围灯状态：" + ex.Message;
            }
        }

        toggleBtn.Click += (_, _) =>
        {
            try
            {
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                var (lightsEnabled, _) = RgbAmbientService.ToggleLights(repo);
                SetFeedback(lightsEnabled ? "已移除临时熄灯标志，氛围灯将恢复同步。" : "已开启临时熄灯标志，氛围灯将在下次采样时熄灭。");
            }
            catch (Exception ex) { SetFeedback("切换灯光失败：" + ex.Message); }
            finally { UpdateStatus(); }
        };

        detectBtn.Click += async (_, _) =>
        {
            detectBtn.IsEnabled = false;
            deviceText.Text = "正在检测 OpenRGB 与 Hi75 设备…";
            try
            {
                string repo = RepoLocator.FindRepositoryRoot() ?? AppContext.BaseDirectory;
                string json = await Task.Run(() => new RgbAmbientService(repo).ListDevicesJson(), _lifetime.Token);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string openRgbSummary;
                if (root.TryGetProperty("openRgb", out var oEl) && oEl.TryGetProperty("reachable", out var rEl) && rEl.GetBoolean())
                {
                    var matched = oEl.GetProperty("devices").EnumerateArray()
                        .Where(d => d.TryGetProperty("matched", out var m) && m.GetBoolean())
                        .Select(d => d.GetProperty("name").GetString() ?? "?")
                        .ToArray();
                    openRgbSummary = matched.Length > 0 ? $"OpenRGB：{string.Join(", ", matched)}" : "OpenRGB：已连接（无匹配设备）";
                }
                else
                {
                    openRgbSummary = "OpenRGB：未连接";
                }
                int col06Count = 0;
                if (root.TryGetProperty("hi75", out var hEl) && hEl.ValueKind == JsonValueKind.Array)
                    col06Count = hEl.EnumerateArray().Count(d => d.TryGetProperty("isCol06", out var c) && c.GetBoolean());
                string hi75Summary = col06Count > 0 ? $"Hi75 Col06：已发现 {col06Count} 个接口" : "Hi75 Col06：未发现";
                deviceText.Text = $"{openRgbSummary} · {hi75Summary}";
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { deviceText.Text = "设备检测失败：" + ex.Message; }
            finally { detectBtn.IsEnabled = true; }
        };

        refreshBtn.Click += (_, _) => { SetFeedback(""); UpdateStatus(); };

        UpdateStatus();
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        btnRow.Children.Add(toggleBtn);
        btnRow.Children.Add(detectBtn);
        btnRow.Children.Add(refreshBtn);
        var inner = new StackPanel { Spacing = 8 };
        inner.Children.Add(new TextBlock { Text = "氛围灯状态与快捷操作", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        inner.Children.Add(statusText);
        inner.Children.Add(deviceText);
        inner.Children.Add(btnRow);
        inner.Children.Add(feedback);
        return new StackPanel { Padding = new Thickness(24, 0, 24, 8), Children = { SettingsUi.Card(inner) } };
    }
}
