using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AxionBox.Core.Config;
using AxionBox.Core.SystemInfra;

namespace AxionBox.Core.Translate;

public sealed partial class TranslationEngine
{
    public async Task<TranslationOutcome> TranslateWithProgressAsync(
        string text,
        string? sourceOverride = null,
        string? targetOverride = null,
        string? resumeFilePath = null,
        string? progressOutputFile = null,
        string? requestId = null,
        CancellationToken ct = default,
        string? traceFilePath = null)
    {
        if (!ControlsStore.IsModuleEnabled(_repoRoot, "translate", defaultWhenMissing: true))
            return new TranslationOutcome(false, "", "none", "auto", "auto", false, "disabled", "翻译已在工具箱设置中关闭", TotalSegments: 1, CompletedSegments: 0, FailedSegments: 1);

        TranslationRouteTrace? trace = CreateRouteTrace(traceFilePath, requestId, resumeFilePath, progressOutputFile);

        string trimmed = text?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            return new TranslationOutcome(false, "", "none", "auto", "auto", false, "empty", "没有可翻译的文本", TotalSegments: 1, CompletedSegments: 0, FailedSegments: 1);

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        int maxChars = Math.Clamp(cfg.GetInt("max_chars", 5000), 100, 20000);
        if (trimmed.Length > maxChars)
            return new TranslationOutcome(false, "", "none", "auto", "auto", false, "too_long", $"文本超出上限 ({maxChars} 字)", TotalSegments: 1, CompletedSegments: 0, FailedSegments: 1);

        if (SymbolsOrDigitsOnlyRegex().IsMatch(trimmed))
            return new TranslationOutcome(true, trimmed, "identity", "auto", "auto", false);

        string srcPref = sourceOverride ?? cfg.GetString("source_language", "auto");
        string tgtPref = targetOverride ?? cfg.GetString("target_language", "auto");
        var (src, tgt) = ResolveDirection(trimmed, srcPref, tgtPref);
        if (src == tgt)
            return new TranslationOutcome(true, trimmed, "identity", src, tgt, false);

        string primary = cfg.GetString("engine", "tencent").Trim().ToLowerInvariant();
        bool fallbackWithoutCreds = cfg.GetBool("fallback_without_credentials", true);
        bool fallbackOnAuth = cfg.GetBool("fallback_on_auth_error", true);
        double timeoutSec = Math.Clamp(cfg.GetDouble("timeout_s", 4.0), 0.25, 30.0);
        int maxCacheFiles = Math.Clamp(cfg.GetInt("cache.max_files", 500), 10, 10000);

        if (trimmed.Length > DefaultMaxSegmentChars)
        {
            var segments = SplitIntoSegments(trimmed, DefaultMaxSegmentChars);
            if (segments.Count > 1)
            {
                string checkpointHash = Sha256Hex($"{src}|{tgt}|{trimmed}");
                var restored = TryLoadCheckpoint(resumeFilePath, checkpointHash, segments.Count);
                int total = segments.Count;
                var translatedSegs = new string?[total];
                int completed = 0;
                int resumed = 0;
                int failed = 0;
                string lastEngine = primary;
                string? anyFallbackFrom = null;
                string? anyFallbackReason = null;
                string? firstErrorCode = null;
                string? firstErrorMessage = null;
                bool allCached = true;

                for (int i = 0; i < total; i++)
                {
                    var (segText, _) = segments[i];
                    if (string.IsNullOrWhiteSpace(segText))
                    {
                        translatedSegs[i] = segText;
                        completed++;
                        continue;
                    }

                    if (restored != null && restored.TryGetValue(i, out string? saved) && !string.IsNullOrEmpty(saved))
                    {
                        translatedSegs[i] = saved;
                        completed++;
                        resumed++;
                        continue;
                    }

                    var segOutcome = await TranslateSingleAsync(
                        segText, src, tgt, primary, fallbackWithoutCreds, fallbackOnAuth, timeoutSec, maxCacheFiles, cfg, ct, trace);
                    if (!segOutcome.Ok)
                    {
                        failed++;
                        firstErrorCode ??= segOutcome.ErrorCode;
                        firstErrorMessage ??= segOutcome.ErrorMessage;
                        allCached = false;
                    }
                    else
                    {
                        translatedSegs[i] = segOutcome.Text;
                        completed++;
                        lastEngine = segOutcome.Engine;
                        if (!string.IsNullOrEmpty(segOutcome.FallbackFrom))
                        {
                            anyFallbackFrom ??= segOutcome.FallbackFrom;
                            anyFallbackReason ??= segOutcome.FallbackReason;
                        }
                        allCached &= segOutcome.Cached;
                        SaveCheckpoint(resumeFilePath, checkpointHash, total, translatedSegs);
                    }

                    WriteProgressProtocol(progressOutputFile, requestId, completed, total, failed);
                }

                if (failed == 0)
                {
                    DeleteCheckpoint(resumeFilePath);
                    var combined = new StringBuilder(trimmed.Length + 64);
                    for (int i = 0; i < total; i++)
                    {
                        combined.Append(translatedSegs[i] ?? "");
                        combined.Append(segments[i].Separator);
                    }
                    return new TranslationOutcome(
                        true,
                        combined.ToString(),
                        lastEngine,
                        src,
                        tgt,
                        allCached,
                        FallbackFrom: anyFallbackFrom,
                        Partial: false,
                        TotalSegments: total,
                        CompletedSegments: completed,
                        FailedSegments: 0,
                        ResumedSegments: resumed,
                        FallbackReason: anyFallbackReason);
                }

                if (completed > 0)
                {
                    var partialBuilder = new StringBuilder(trimmed.Length + 64);
                    for (int i = 0; i < total; i++)
                    {
                        partialBuilder.Append(translatedSegs[i] ?? segments[i].Text);
                        partialBuilder.Append(segments[i].Separator);
                    }
                    return new TranslationOutcome(
                        false,
                        partialBuilder.ToString(),
                        "mixed",
                        src,
                        tgt,
                        false,
                        ErrorCode: NormalizeAhkErrorCode(firstErrorCode),
                        ErrorMessage: firstErrorMessage ?? "部分段落翻译失败，可重试",
                        FallbackFrom: anyFallbackFrom,
                        Partial: true,
                        TotalSegments: total,
                        CompletedSegments: completed,
                        FailedSegments: failed,
                        ResumedSegments: resumed,
                        FallbackReason: anyFallbackReason);
                }

                return new TranslationOutcome(
                    false,
                    "",
                    lastEngine,
                    src,
                    tgt,
                    false,
                    ErrorCode: NormalizeAhkErrorCode(firstErrorCode),
                    ErrorMessage: firstErrorMessage ?? "翻译服务暂时不可用",
                    FallbackFrom: anyFallbackFrom,
                    Partial: false,
                    TotalSegments: total,
                    CompletedSegments: 0,
                    FailedSegments: failed,
                    ResumedSegments: resumed,
                    FallbackReason: anyFallbackReason);
            }
        }

        return await TranslateSingleAsync(
            trimmed, src, tgt, primary, fallbackWithoutCreds, fallbackOnAuth, timeoutSec, maxCacheFiles, cfg, ct, trace);
    }


    private static string NormalizeAhkErrorCode(string? code) => code switch
    {
        "auth_failed" or "auth_cooldown" or "credentials_missing" => "auth",
        "timeout" => "timeout",
        "too_long" => "too_long",
        "config" => "config",
        _ => "network"
    };

    private static Dictionary<int, string>? TryLoadCheckpoint(string? path, string expectedHash, int expectedTotal)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(path, 512 * 1024));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("hash", out var hEl) || !string.Equals(hEl.GetString(), expectedHash, StringComparison.Ordinal))
                return null;
            if (!root.TryGetProperty("total", out var tEl) || !tEl.TryGetInt32(out int total) || total != expectedTotal)
                return null;
            if (!root.TryGetProperty("segments", out var segEl) || segEl.ValueKind != JsonValueKind.Object)
                return null;
            var map = new Dictionary<int, string>();
            foreach (var prop in segEl.EnumerateObject())
            {
                if (int.TryParse(prop.Name, out int idx) && idx >= 0 && idx < expectedTotal && prop.Value.ValueKind == JsonValueKind.String)
                    map[idx] = prop.Value.GetString() ?? "";
            }
            return map;
        }
        catch { return null; }
    }

    private static void SaveCheckpoint(string? path, string hash, int total, string?[] translatedSegs)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var dict = new Dictionary<string, string>();
            for (int i = 0; i < translatedSegs.Length; i++)
            {
                if (translatedSegs[i] != null)
                    dict[i.ToString()] = translatedSegs[i]!;
            }
            AtomicFile.WriteTextAtomic(path, JsonSerializer.Serialize(new { version = 1, hash, total, segments = dict }));
        }
        catch { }
    }

    private static void DeleteCheckpoint(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void WriteProgressProtocol(string? outputFile, string? requestId, int completed, int total, int failed)
    {
        if (string.IsNullOrWhiteSpace(outputFile)) return;
        try
        {
            string reqLine = !string.IsNullOrWhiteSpace(requestId) ? $"version=1\nrequest_id={requestId}\n" : "version=1\n";
            AtomicFile.WriteTextAtomic(outputFile, $"{reqLine}status=progress\ncompleted={completed}\ntotal={total}\nfailed={failed}\n");
        }
        catch { }
    }


    public static List<(string Text, string Separator)> SplitIntoSegments(string text, int maxSegmentChars = DefaultMaxSegmentChars)
    {
        var result = new List<(string Text, string Separator)>();
        if (string.IsNullOrEmpty(text))
            return result;
        if (text.Length <= maxSegmentChars)
        {
            result.Add((text, ""));
            return result;
        }

        // First split on paragraph breaks ("\r\n\r\n" or "\n\n") preserving exact separators.
        var blocks = SplitPreservingSeparator(text, "\r\n\r\n", "\n\n");
        foreach (var (block, sep) in blocks)
        {
            if (block.Length <= maxSegmentChars)
            {
                result.Add((block, sep));
                continue;
            }

            // Next split oversized paragraphs on single newlines.
            var lines = SplitPreservingSeparator(block, "\r\n", "\n");
            for (int li = 0; li < lines.Count; li++)
            {
                string line = lines[li].Text;
                string lineSep = li == lines.Count - 1 ? sep : lines[li].Separator;
                if (line.Length <= maxSegmentChars)
                {
                    result.Add((line, lineSep));
                    continue;
                }

                // Fall back to sentence/space-aware chunking without breaking UTF-16 surrogate pairs.
                int pos = 0;
                while (pos < line.Length)
                {
                    int remaining = line.Length - pos;
                    if (remaining <= maxSegmentChars)
                    {
                        result.Add((line[pos..], lineSep));
                        break;
                    }

                    int limit = pos + maxSegmentChars;
                    int cut = -1;
                    int minCut = pos + Math.Max(1, maxSegmentChars / 2);
                    for (int i = limit - 1; i >= minCut; i--)
                    {
                        char ch = line[i];
                        if (ch is '。' or '！' or '？' or '.' or '!' or '?' or ';' or '；')
                        {
                            cut = i + 1;
                            break;
                        }
                    }
                    if (cut < 0)
                    {
                        for (int i = limit - 1; i >= minCut; i--)
                        {
                            if (char.IsWhiteSpace(line[i]))
                            {
                                cut = i + 1;
                                break;
                            }
                        }
                    }
                    if (cut < 0)
                    {
                        cut = limit;
                        if (cut > pos && cut < line.Length && char.IsHighSurrogate(line[cut - 1]) && char.IsLowSurrogate(line[cut]))
                            cut--;
                    }
                    result.Add((line[pos..cut], ""));
                    pos = cut;
                }
            }
        }
        return result;
    }

    private static List<(string Text, string Separator)> SplitPreservingSeparator(string text, string sepA, string sepB)
    {
        var items = new List<(string Text, string Separator)>();
        int start = 0;
        while (start < text.Length)
        {
            int idxA = text.IndexOf(sepA, start, StringComparison.Ordinal);
            int idxB = text.IndexOf(sepB, start, StringComparison.Ordinal);
            int idx;
            string sep;
            if (idxA >= 0 && (idxB < 0 || idxA <= idxB)) { idx = idxA; sep = sepA; }
            else if (idxB >= 0) { idx = idxB; sep = sepB; }
            else
            {
                items.Add((text[start..], ""));
                break;
            }
            items.Add((text[start..idx], sep));
            start = idx + sep.Length;
        }
        return items;
    }

}
