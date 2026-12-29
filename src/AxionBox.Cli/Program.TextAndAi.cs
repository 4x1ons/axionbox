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

namespace AxionBox.Cli;

/// <summary>
/// Unified .NET 10 CLI replacing scattered PowerShell scripts for audio, theme, capture,
/// toast, clipboard image save, translate, native WinRT OCR, credentials, and watchdog.
/// </summary>
internal static partial class Program
{
    private static async Task<int> HandleTranslateAsync(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string? text = GetOption(args, "--text");
        string? inputFile = GetOption(args, "--input-file");
        if (string.IsNullOrEmpty(text) && !string.IsNullOrEmpty(inputFile) && File.Exists(inputFile))
            text = AtomicFile.ReadTextBounded(inputFile, 256 * 1024);
        if (string.IsNullOrEmpty(text) && Console.IsInputRedirected)
            text = await Console.In.ReadToEndAsync();

        string? src = GetOption(args, "--source") ?? GetOption(args, "--source-language");
        string? tgt = GetOption(args, "--target") ?? GetOption(args, "--target-language");
        string? outputFile = GetOption(args, "--output-file");
        string? requestId = GetOption(args, "--request-id");
        string? resumeFile = GetOption(args, "--resume-file");
        string? traceFile = GetOption(args, "--trace-file");
        if (!string.IsNullOrWhiteSpace(traceFile) && !string.IsNullOrWhiteSpace(inputFile))
        {
            try
            {
                if (string.Equals(Path.GetFullPath(traceFile), Path.GetFullPath(inputFile), StringComparison.OrdinalIgnoreCase))
                    traceFile = null;
            }
            catch { traceFile = null; }
        }
        _ = GetOption(args, "--config"); // accepted for CLI compatibility with translate.py

        string effectiveText = text ?? "";
        TranslationOutcome? outcome = null;

        // Fast-path through resident Named Pipe RPC for short non-checkpointed requests.
        if (!noRpc && string.IsNullOrWhiteSpace(resumeFile) && string.IsNullOrWhiteSpace(traceFile) && effectiveText.Length <= 1800)
        {
            var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                repo,
                new { cmd = "translate", text = effectiveText, source = src, target = tgt },
                connectTimeoutMs: 150,
                readTimeoutMs: 15000);
            if (connected && !string.IsNullOrWhiteSpace(rpcJson))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<TranslationOutcome>(rpcJson);
                    if (parsed != null && !string.IsNullOrWhiteSpace(parsed.Engine))
                        outcome = parsed;
                }
                catch { }
            }
        }

        if (outcome == null)
        {
            var engine = new TranslationEngine(repo);
            outcome = !string.IsNullOrWhiteSpace(resumeFile) || !string.IsNullOrWhiteSpace(requestId) || !string.IsNullOrWhiteSpace(traceFile) || effectiveText.Length > 1800
                ? await engine.TranslateWithProgressAsync(effectiveText, src, tgt, resumeFile, outputFile, requestId, traceFilePath: traceFile)
                : await engine.TranslateAsync(effectiveText, src, tgt);
        }

        if (!string.IsNullOrWhiteSpace(outputFile))
        {
            var sb = new StringBuilder();
            sb.Append("version=1\n");
            if (!string.IsNullOrWhiteSpace(requestId))
                sb.Append($"request_id={requestId}\n");

            string status = outcome.Ok ? "ok" : (outcome.Partial ? "partial" : "error");
            sb.Append($"status={status}\n");
            sb.Append($"engine={outcome.Engine}\n");
            if (!string.IsNullOrEmpty(outcome.FallbackFrom))
            {
                sb.Append($"preferred_engine={outcome.FallbackFrom}\n");
                sb.Append($"fallback={outcome.FallbackFrom}\n");
                sb.Append($"fallback_reason={outcome.FallbackReason ?? "network"}\n");
            }
            else
            {
                sb.Append("fallback=none\n");
            }
            sb.Append($"source={outcome.SourceLang}\n");
            sb.Append($"target={outcome.TargetLang}\n");
            sb.Append($"cached={(outcome.Cached ? 1 : 0)}\n");
            sb.Append($"total={outcome.TotalSegments}\n");
            sb.Append($"completed={outcome.CompletedSegments}\n");
            sb.Append($"failed={outcome.FailedSegments}\n");
            sb.Append($"resumed={outcome.ResumedSegments}\n");
            if (!outcome.Ok)
            {
                sb.Append($"code={outcome.ErrorCode ?? "internal"}\n");
                sb.Append($"message={outcome.ErrorMessage ?? "翻译失败"}\n");
                sb.Append($"detail={outcome.ErrorMessage ?? ""}\n");
            }
            sb.Append($"text={outcome.Text}");
            AtomicFile.WriteTextAtomic(outputFile, sb.ToString());
            return 0;
        }
        Console.WriteLine(JsonSerializer.Serialize(outcome));
        return outcome.Ok ? 0 : 1;
    }

    private static async Task<int> HandleAiVisionAsync(string repo, string[] args)
    {
        string? imagePath = GetOption(args, "--image") ?? (args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0] : null);
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            Console.Error.WriteLine("ERROR|missing_image");
            return 2;
        }
        string prompt = GetOption(args, "--prompt") ?? "";
        string ext = Path.GetExtension(imagePath).ToLowerInvariant();
        string mime = ext switch { ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", _ => "image/png" };
        byte[] bytes = await File.ReadAllBytesAsync(imagePath);

        var engine = new TranslationEngine(repo);
        int written = 0;
        var (ok, text) = await engine.AnalyzeImageStreamAsync(bytes, mime, prompt, partial =>
        {
            if (partial.Length > written)
            {
                Console.Write(partial[written..]);
                written = partial.Length;
            }
            return Task.CompletedTask;
        });
        if (!ok)
        {
            Console.Error.WriteLine($"ERROR|{text}");
            return 1;
        }
        if (written < text.Length) Console.Write(text[written..]);
        Console.WriteLine();
        return 0;
    }

    private static async Task<int> HandleOcrWinRtAsync(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string? file = GetOption(args, "--image") ?? args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(file)) return 2;
        string? lang = GetOption(args, "--lang");
        if (!noRpc && File.Exists(file))
        {
            var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                repo,
                new { cmd = "ocr-winrt", image = file, lang },
                connectTimeoutMs: 150,
                readTimeoutMs: 15000);
            if (connected && !string.IsNullOrWhiteSpace(rpcJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rpcJson);
                    if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True
                        && doc.RootElement.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                    {
                        Console.WriteLine(tEl.GetString() ?? "");
                        return 0;
                    }
                }
                catch { }
            }
        }
        string text = await WindowsNativeOcrService.RecognizeImageFileAsync(file, lang);
        Console.WriteLine(text);
        return 0;
    }

    private static async Task<int> HandleOcrTieredAsync(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string? file = GetOption(args, "--image") ?? args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return 2;
        string? lang = GetOption(args, "--lang");
        bool fallbackRapid = args.Contains("--fallback-rapidocr", StringComparer.OrdinalIgnoreCase);
        bool winRtTried = false;

        if (!noRpc)
        {
            var rpcSw = System.Diagnostics.Stopwatch.StartNew();
            var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                repo,
                new { cmd = "ocr-winrt", image = file, lang },
                connectTimeoutMs: 150,
                readTimeoutMs: 10000);
            rpcSw.Stop();
            if (connected && !string.IsNullOrWhiteSpace(rpcJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rpcJson);
                    if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True
                        && doc.RootElement.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                    {
                        string rpcText = tEl.GetString() ?? "";
                        winRtTried = true;
                        if (!string.IsNullOrWhiteSpace(rpcText) || !fallbackRapid)
                        {
                            Console.WriteLine(JsonSerializer.Serialize(new { ok = !string.IsNullOrWhiteSpace(rpcText), engine = "winrt", viaRpc = true, elapsedMs = rpcSw.ElapsedMilliseconds, text = rpcText }));
                            return string.IsNullOrWhiteSpace(rpcText) ? 1 : 0;
                        }
                    }
                }
                catch { }
            }
        }

        if (!winRtTried)
        {
            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(file);
                var (text, lines, elapsedMs) = await WindowsNativeOcrService.RecognizeWithMetricsAsync(bytes, lang);
                if (!string.IsNullOrWhiteSpace(text) || !fallbackRapid)
                {
                    Console.WriteLine(JsonSerializer.Serialize(new { ok = !string.IsNullOrWhiteSpace(text), engine = "winrt", lines, elapsedMs, text }));
                    return string.IsNullOrWhiteSpace(text) ? 1 : 0;
                }
            }
            catch when (fallbackRapid)
            {
                // Fall through to RapidOCR
            }
        }

        string ocrDir = Path.Combine(repo, "tools", "raycast-scripts", "ocr");
        string ocrScript = Path.Combine(ocrDir, "ocr.py");
        string ocrHost = Path.Combine(ocrDir, "ocr_host.py");
        string pyvenvCfg = Path.Combine(ocrDir, ".venv314", "pyvenv.cfg");
        string venvPy = Path.Combine(ocrDir, ".venv314", "Scripts", "python.exe");
        string pythonExe = File.Exists(venvPy) ? venvPy : "python.exe";
        string launchArgs = $"\"{ocrScript}\" --image \"{file}\" --stdout";

        // Prefer the matching Python 3.14 base host (-I -S ocr_host.py) when declared in pyvenv.cfg.
        if (File.Exists(ocrHost) && File.Exists(pyvenvCfg))
        {
            string? homeDir = null;
            bool is314 = false;
            foreach (string rawLine in File.ReadLines(pyvenvCfg))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("home", StringComparison.OrdinalIgnoreCase) && line.Contains('='))
                    homeDir = line[(line.IndexOf('=') + 1)..].Trim();
                else if ((line.StartsWith("version_info", StringComparison.OrdinalIgnoreCase) || line.StartsWith("version", StringComparison.OrdinalIgnoreCase))
                    && line.Contains('='))
                {
                    string v = line[(line.IndexOf('=') + 1)..].Trim();
                    if (v.StartsWith("3.14", StringComparison.Ordinal))
                        is314 = true;
                }
            }
            if (is314 && !string.IsNullOrEmpty(homeDir))
            {
                string basePy = Path.Combine(homeDir, "python.exe");
                if (File.Exists(basePy))
                {
                    pythonExe = basePy;
                    launchArgs = $"-I -S \"{ocrHost}\" --image \"{file}\" --stdout";
                }
            }
        }

        if (!File.Exists(ocrScript))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { ok = false, engine = "rapidocr", error = "ocr_script_missing" }));
            return 1;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = pythonExe,
            Arguments = launchArgs,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc == null)
            return 1;
        string stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        sw.Stop();
        Console.WriteLine(JsonSerializer.Serialize(new { ok = proc.ExitCode == 0, engine = "rapidocr", elapsedMs = sw.ElapsedMilliseconds, text = stdout.Trim() }));
        return proc.ExitCode;
    }

}
