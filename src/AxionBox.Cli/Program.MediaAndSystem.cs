using System.Text;
using System.Text.Json;
using AxionBox.Core.Audio;
using AxionBox.Core.Capture;
using AxionBox.Core.Config;
using AxionBox.Core.Ocr;
using AxionBox.Core.Ops;
using AxionBox.Core.Rgb;
using AxionBox.Core.SystemInfra;
using AxionBox.Core.Theme;
using AxionBox.Core.Translate;
using AxionBox.Core.Tts;

namespace AxionBox.Cli;

/// <summary>
/// Unified .NET 10 CLI replacing scattered PowerShell scripts for audio, theme, capture,
/// toast, clipboard image save, translate, native WinRT OCR, credentials, and watchdog.
/// </summary>
internal static partial class Program
{
    private static int HandleAudio(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        if (!noRpc && !args.Contains("--list"))
        {
            if (args.Contains("--get"))
            {
                var (ok, json) = ToolboxRpcClient.TryCall(repo, "audio-get", timeoutMs: 150);
                if (ok && !string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                        {
                            string name = doc.RootElement.TryGetProperty("current", out var curEl) ? curEl.GetString() ?? "" : "";
                            Console.WriteLine(!string.IsNullOrEmpty(name) ? $"CURRENT|{name}" : "NO_DEFAULT");
                            return 0;
                        }
                    }
                    catch { }
                }
            }
            else
            {
                string rpcCmd = args.Contains("--ensure-headset") ? "audio-ensure-headset" : "audio-toggle";
                var (ok, json) = ToolboxRpcClient.TryCallPayload(repo, new { cmd = rpcCmd }, connectTimeoutMs: 150, readTimeoutMs: 45000);
                if (ok && !string.IsNullOrWhiteSpace(json))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("code", out var cEl) && cEl.ValueKind == JsonValueKind.String)
                        {
                            string code = cEl.GetString() ?? "";
                            string detail = doc.RootElement.TryGetProperty("detail", out var dEl) ? dEl.GetString() ?? "" : "";
                            Console.WriteLine($"{code}|{detail}");
                            return doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True ? 0 : 1;
                        }
                    }
                    catch { }
                }
            }
        }

        var svc = new AudioSwitcherService(repo);
        if (args.Contains("--list"))
        {
            foreach (var d in svc.ListDevices(1, out _))
                Console.WriteLine($"{(d.IsDefault ? "*" : " ")}|{d.Name}|{d.Id}");
            return 0;
        }
        if (args.Contains("--get"))
        {
            var cur = svc.ListDevices(1, out _).FirstOrDefault(d => d.IsDefault);
            Console.WriteLine(cur != null ? $"CURRENT|{cur.Name}" : "NO_DEFAULT");
            return 0;
        }
        if (args.Contains("--ensure-headset"))
        {
            var r = svc.EnsureHeadset();
            Console.WriteLine($"{r.Code}|{r.Detail}");
            return r.Code is "SWITCHED" or "ALREADY" ? 0 : 1;
        }

        var toggle = svc.Toggle();
        Console.WriteLine($"{toggle.Code}|{toggle.Detail}");
        return toggle.Code is "SWITCHED" or "ONLY_ONE" ? 0 : 1;
    }

    private static async Task<int> HandleThemeAsync(string repo, string[] args)
    {
        var engine = new ThemeSchedulerEngine(repo);
        string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "apply";
        bool force = args.Contains("--force");

        switch (sub)
        {
            case "light":
            {
                var r = await engine.ApplyModeAsync(ThemeMode.Light, force);
                Console.WriteLine(JsonSerializer.Serialize(r));
                return r.Applied ? 0 : 1;
            }
            case "dark":
            {
                var r = await engine.ApplyModeAsync(ThemeMode.Dark, force);
                Console.WriteLine(JsonSerializer.Serialize(r));
                return r.Applied ? 0 : 1;
            }
            case "apply":
            {
                var r = await engine.ReconcileCurrentAsync(force);
                Console.WriteLine(JsonSerializer.Serialize(r));
                return r.Applied ? 0 : 1;
            }
            case "cursors":
            {
                bool ok = await engine.ApplyCursorsForCurrentModeAsync();
                Console.WriteLine(ok ? "OK|cursors" : "SKIP|cursors");
                return ok ? 0 : 1;
            }
            case "next-wallpaper":
            {
                bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
                if (!noRpc)
                {
                    var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                        repo,
                        new { cmd = "theme-next-wallpaper" },
                        connectTimeoutMs: 150,
                        readTimeoutMs: 15000);
                    if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(rpcJson);
                            bool rpcOk = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                            string? wp = doc.RootElement.TryGetProperty("wallpaperPath", out var wpEl) && wpEl.ValueKind == JsonValueKind.String ? wpEl.GetString() : null;
                            bool lockOk = doc.RootElement.TryGetProperty("lockScreenSynced", out var lsEl) && lsEl.ValueKind == JsonValueKind.True;
                            string? err = doc.RootElement.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String ? eEl.GetString() : null;
                            if (rpcOk)
                            {
                                string file = Path.GetFileName(wp ?? "");
                                if (!lockOk)
                                    ToastService.Show("壁纸已切换（锁屏同步失败）", $"{file}: {err}");
                                Console.WriteLine($"OK|{wp}|lock={lockOk}");
                                return 0;
                            }
                            ToastService.Show("切换壁纸失败", err ?? "unknown");
                            Console.WriteLine($"ERROR|{err}");
                            return 1;
                        }
                        catch { }
                    }
                }
                var r = await engine.NextWallpaperAsync();
                if (r.Ok)
                {
                    string file = Path.GetFileName(r.WallpaperPath ?? "");
                    if (!r.LockScreenSynced)
                        ToastService.Show("壁纸已切换（锁屏同步失败）", $"{file}: {r.Error}");
                    Console.WriteLine($"OK|{r.WallpaperPath}|lock={r.LockScreenSynced}");
                    return 0;
                }
                ToastService.Show("切换壁纸失败", r.Error ?? "unknown");
                Console.WriteLine($"ERROR|{r.Error}");
                return 1;
            }
            case "reload":
            {
                bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
                if (!noRpc)
                {
                    var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                        repo,
                        new { cmd = "theme-reload" },
                        connectTimeoutMs: 250,
                        readTimeoutMs: 15000);
                    if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(rpcJson);
                            bool rpcOk = doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                            if (rpcOk)
                            {
                                bool hosted = doc.RootElement.TryGetProperty("hosted", out var hEl) && hEl.ValueKind == JsonValueKind.True;
                                Console.WriteLine($"OK|theme-reload|hosted={hosted}");
                                return 0;
                            }
                        }
                        catch { }
                    }
                }
                var r = await engine.ReconcileCurrentAsync(force: false);
                Console.WriteLine($"OK|theme-reload|fallback|mode={r.Mode}");
                return 0;
            }
            case "status":
            {
                var (today, tomorrow) = await engine.ComputeSchedulePairAsync(DateTimeOffset.Now);
                var desired = SunScheduleCalculator.GetDesiredMode(DateTimeOffset.Now, today);
                var next = SunScheduleCalculator.GetNextTransitionUtc(DateTimeOffset.Now, today, tomorrow);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    enabled = engine.IsEnabled(),
                    desired = desired.ToString(),
                    source = today.Source,
                    sunrise = today.SunriseLocal.ToString("HH:mm"),
                    sunset = today.SunsetLocal.ToString("HH:mm"),
                    nextTransitionUtc = next.ToString("O")
                }));
                return 0;
            }
            default:
                return UnknownCommand("theme " + sub);
        }
    }

    private static async Task<int> HandleCaptureAsync(string repo, string[] args)
    {
        var svc = new CaptureService(repo);
        string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "watch";
        string modeArg = GetOption(args, "--mode") ?? "screenshot";
        var mode = modeArg.Equals("record", StringComparison.OrdinalIgnoreCase) ? CaptureMode.Record : CaptureMode.Screenshot;

        if (sub == "watch")
        {
            string? dir = GetOption(args, "--dir");
            string? sessionId = GetOption(args, "--session-id");
            var outcome = await svc.WatchAndProcessAsync(mode, dir, sessionId: sessionId);
            Console.WriteLine(JsonSerializer.Serialize(outcome));
            return outcome.State is "completed" or "partial" or "processing_disabled" or "stopped" ? 0 : 1;
        }
        if (sub == "copy" && args.Length >= 2)
        {
            string target = GetOption(args, "--path") ?? args[1];
            return CaptureService.TryCopyFileDropToClipboard(target) ? 0 : 1;
        }
        return UnknownCommand("capture " + sub);
    }

    private static int HandleToast(string repo, string[] args)
    {
        if (args.Contains("--register-aumid", StringComparer.OrdinalIgnoreCase))
        {
            string srcLogo = Path.Combine(repo, "tools", "ime-hud-winui", "Assets", "axionbox-logo.png");
            string outLogo = Path.Combine(repo, "tools", "ime-hud-winui", "out", "Assets", "axionbox-logo.png");
            string? explicitLogo = File.Exists(srcLogo) ? srcLogo : (File.Exists(outLogo) ? outLogo : null);
            string? iconUri = ToastService.EnsureAumidRegistered(explicitLogo);
            bool ok = !string.IsNullOrWhiteSpace(iconUri);
            Console.WriteLine(JsonSerializer.Serialize(new { ok, appId = ToastService.DefaultAppId, iconUri }));
            return ok ? 0 : 1;
        }

        string title = GetOption(args, "--title") ?? (args.Length > 0 ? args[0] : "AxionBox");
        string message = GetOption(args, "--message") ?? (args.Length > 1 ? args[1] : "");
        bool sound = args.Contains("--sound");
        bool dryRun = args.Contains("--dry-run", StringComparer.OrdinalIgnoreCase);
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);

        if (dryRun)
        {
            _ = ToastService.BuildToastXml(title, message, silent: !sound);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                ok = true,
                dryRun = true,
                appId = ToastService.DefaultAppId,
                title,
                message,
                silent = !sound
            }));
            return 0;
        }

        if (!noRpc)
        {
            var (connected, json) = ToolboxRpcClient.TryCallPayload(
                repo,
                new { cmd = "toast", title, message, silent = !sound },
                connectTimeoutMs: 150,
                readTimeoutMs: 1500);
            if (connected && !string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                        return 0;
                }
                catch { }
            }
        }

        return ToastService.Show(title, message, silent: !sound) ? 0 : 1;
    }

    private static async Task<int> HandleClipboardSaveImageAsync(string[] args)
    {
        string? outPath = GetOption(args, "--out") ?? (args.Length > 0 ? args[0] : null);
        if (string.IsNullOrWhiteSpace(outPath)) return 2;
        bool saved = await ClipboardImageService.SaveImageAsync(outPath);
        Console.WriteLine(saved ? $"OK|{outPath}" : "NO_IMAGE");
        return saved ? 0 : 1;
    }

    private static async Task<int> HandleTtsAsync(string repo, string[] args)
    {
        string sub = args.Length > 0 ? args[0].ToLowerInvariant() : "voices";
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);

        if (sub == "voices")
        {
            if (!noRpc)
            {
                var (connected, resp) = ToolboxRpcClient.TryCall(repo, "tts-voices", timeoutMs: 250);
                if (connected && !string.IsNullOrWhiteSpace(resp))
                {
                    Console.WriteLine(resp);
                    return 0;
                }
            }
            var voices = WindowsNativeTtsService.ListVoices();
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, voices }));
            return 0;
        }

        if (sub == "stop")
        {
            if (!noRpc)
            {
                var (connected, resp) = ToolboxRpcClient.TryCall(repo, "tts-stop", timeoutMs: 250);
                if (connected && !string.IsNullOrWhiteSpace(resp))
                {
                    Console.WriteLine(resp);
                    return 0;
                }
            }
            WindowsNativeTtsService.StopPlayback();
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, stopped = true }));
            return 0;
        }

        if (sub == "cache-stats")
        {
            if (!noRpc)
            {
                var (connected, resp) = ToolboxRpcClient.TryCall(repo, "tts-cache-stats", timeoutMs: 250);
                if (connected && !string.IsNullOrWhiteSpace(resp))
                {
                    Console.WriteLine(resp);
                    return 0;
                }
            }
            var stats = WindowsNativeTtsService.GetAudioCacheStats();
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, fileCount = stats.FileCount, totalBytes = stats.TotalBytes }));
            return 0;
        }

        if (sub == "cache-clear")
        {
            if (!noRpc)
            {
                var (connected, resp) = ToolboxRpcClient.TryCall(repo, "tts-cache-clear", timeoutMs: 250);
                if (connected && !string.IsNullOrWhiteSpace(resp))
                {
                    Console.WriteLine(resp);
                    return 0;
                }
            }
            int deleted = WindowsNativeTtsService.ClearAudioCache();
            Console.WriteLine(JsonSerializer.Serialize(new { ok = true, deleted }));
            return 0;
        }

        if (sub == "speak")
        {
            string? text = GetOption(args, "--text");
            string? inputFile = GetOption(args, "--input-file");
            string? requestId = GetOption(args, "--request-id");
            string? resultFile = GetOption(args, "--result-file");

            if (string.IsNullOrWhiteSpace(text) && !string.IsNullOrWhiteSpace(inputFile))
            {
                try
                {
                    text = File.ReadAllText(inputFile, Encoding.UTF8);
                }
                catch
                {
                    WriteTtsProtocolResult(resultFile, requestId, "failed", "input", "input");
                    Console.Error.WriteLine("ERROR|input_unreadable|Cannot read --input-file");
                    return 1;
                }
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                WriteTtsProtocolResult(resultFile, requestId, "failed", "input", "input");
                Console.Error.WriteLine("ERROR|missing_text|Use --text \"...\" or --input-file <path>");
                return 2;
            }
            if (!noRpc && string.IsNullOrWhiteSpace(resultFile))
            {
                var (connected, resp) = ToolboxRpcClient.TryCallPayload(repo, new { cmd = "tts-speak", text }, connectTimeoutMs: 150, readTimeoutMs: 1500);
                if (connected && !string.IsNullOrWhiteSpace(resp))
                {
                    Console.WriteLine(resp);
                    return 0;
                }
            }
            try
            {
                using var player = new NativeTtsPlayer();
                await player.SpeakAsync(repo, text);
                WriteTtsProtocolResult(resultFile, requestId, "success", "none", "complete");
                Console.WriteLine(JsonSerializer.Serialize(new { ok = true, completed = true, chars = text.Length }));
                return 0;
            }
            catch (OperationCanceledException)
            {
                WriteTtsProtocolResult(resultFile, requestId, "cancelled", "cancelled", "playback");
                return 130;
            }
            catch (Exception ex)
            {
                WriteTtsProtocolResult(resultFile, requestId, "failed", "synthesis", "synthesis");
                Console.Error.WriteLine($"ERROR|tts_failed|{ex.GetType().Name}");
                return 1;
            }
        }

        return UnknownCommand("tts " + sub);
    }

    private static void WriteTtsProtocolResult(string? resultFile, string? requestId, string status, string errorKind, string stage)
    {
        if (string.IsNullOrWhiteSpace(resultFile) || string.IsNullOrWhiteSpace(requestId))
            return;
        string payload = $"version=1\nrequest_id={requestId}\nstatus={status}\nerror_kind={errorKind}\nstage={stage}\n";
        AtomicFile.WriteTextAtomic(resultFile, payload);
    }

}
