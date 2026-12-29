using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AxionBox.Core.Config;
using AxionBox.Core.SystemInfra;

namespace AxionBox.Core.Translate;

public sealed record TranslationOutcome(
    bool Ok,
    string Text,
    string Engine,
    string SourceLang,
    string TargetLang,
    bool Cached,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? FallbackFrom = null,
    bool Partial = false,
    int TotalSegments = 1,
    int CompletedSegments = 1,
    int FailedSegments = 0,
    int ResumedSegments = 0,
    string? FallbackReason = null);

public sealed record AiPromptPreset(string Id, string Label, string SystemPrompt);

/// <summary>
/// Bounded, text-free per-engine route summary compatible with tools/translate/engine_trace.py.
/// </summary>
public sealed partial class TranslationRouteTrace
{
    private static readonly string[] EngineOrder = ["tencent", "aliyun", "openai", "ollama", "google_gtx", "mymemory"];
    private static readonly HashSet<string> AllowedOutcomes = ["ok", "failed", "cached", "skipped"];
    private static readonly HashSet<string> AllowedKinds = ["none", "credentials", "cooldown", "auth", "timeout", "tls", "http", "network", "response", "too_long", "internal"];

    private sealed class RouteStats
    {
        public int Calls;
        public int Failed;
        public int Cached;
        public int Skipped;
        public long ElapsedMs;
        public string Kind = "none";
    }

    private readonly string _path;
    private readonly string _requestId;
    private readonly Dictionary<string, RouteStats> _routes = new(StringComparer.Ordinal);

    public TranslationRouteTrace(string path, string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !RequestIdRegex().IsMatch(requestId))
            throw new ArgumentException("invalid_request_id", nameof(requestId));
        _path = path;
        _requestId = requestId;
    }

    public static string NormalizeEngine(string engine) => engine.Trim().ToLowerInvariant() switch
    {
        "google" => "google_gtx",
        "llm" => "openai",
        var other => other
    };

    public static string ClassifyFailureKind(Exception error)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        Exception? cur = error;
        for (int i = 0; i < 8 && cur != null && seen.Add(cur); i++)
        {
            if (cur is TimeoutException or OperationCanceledException)
                return "timeout";
            if (cur is System.Security.Authentication.AuthenticationException)
                return "tls";
            if (cur is HttpRequestException hre)
                return hre.StatusCode.HasValue ? "http" : "network";
            if (cur is IOException or System.Net.Sockets.SocketException)
                return "network";
            cur = cur.InnerException;
        }
        return error is JsonException or FormatException or InvalidOperationException ? "response" : "internal";
    }

    public void Record(string engine, string outcome, long elapsedMs = 0, string kind = "none")
    {
        string norm = NormalizeEngine(engine);
        if (!EngineOrder.Contains(norm, StringComparer.Ordinal) || !AllowedOutcomes.Contains(outcome) || !AllowedKinds.Contains(kind))
            return;

        if (!_routes.TryGetValue(norm, out var stats))
        {
            stats = new RouteStats();
            _routes[norm] = stats;
        }

        if (outcome is "ok" or "failed")
        {
            stats.Calls = Math.Min(200, stats.Calls + 1);
            stats.ElapsedMs = Math.Min(7_200_000, stats.ElapsedMs + Math.Clamp(elapsedMs, 0, 7_200_000));
            if (outcome == "failed")
                stats.Failed = Math.Min(stats.Calls, stats.Failed + 1);
        }
        else if (outcome == "cached")
        {
            stats.Cached = Math.Min(200, stats.Cached + 1);
        }
        else
        {
            stats.Skipped = Math.Min(200, stats.Skipped + 1);
        }

        if (kind != "none" && (outcome == "failed" || stats.Failed == 0))
            stats.Kind = kind;

        WriteAtomic();
    }

    private void WriteAtomic()
    {
        var sb = new StringBuilder();
        sb.Append("version=1\nrequest_id=").Append(_requestId).Append('\n');
        foreach (string engine in EngineOrder)
        {
            if (!_routes.TryGetValue(engine, out var s))
                continue;
            sb.Append("route_").Append(engine).Append('=')
              .Append(s.Calls).Append(',')
              .Append(s.Failed).Append(',')
              .Append(s.Cached).Append(',')
              .Append(s.Skipped).Append(',')
              .Append(s.ElapsedMs).Append(',')
              .Append(s.Kind).Append('\n');
        }
        try
        {
            AtomicFile.WriteTextAtomic(_path, sb.ToString());
        }
        catch
        {
            // A diagnostic write failure must never fail a usable translation.
        }
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex RequestIdRegex();
}

/// <summary>
/// Native .NET 10 HTTP/2 pooled translation engine with zero cold-start latency.
/// Supports Tencent Cloud (TC3-HMAC-SHA256), Google GTX, and OpenAI-Compatible / local Ollama (TranslateGemma).
/// Reads secrets from DPAPI CredentialStore or env vars (never from plaintext Git-tracked TOML).
/// </summary>
public sealed partial class TranslationEngine
{
    private const int MaxHttpResponseBytes = 2 * 1024 * 1024;
    private const int AuthCooldownSeconds = 300;
    private const int DefaultMaxSegmentChars = 1800;

    private const int MaxVisionImageBytes = 4 * 1024 * 1024;

    private static readonly AiPromptPreset[] BuiltInPresets =
    [
        new("polish", "润色英文", "You are a concise writing editor. Polish the user's text into natural, clear, idiomatic English. Output ONLY the polished text without explanation."),
        new("summarize", "总结要点", "You are a concise assistant. Summarize the key points of the user's text in Simplified Chinese using short bullet points."),
        new("explain", "解释代码", "You are a senior software engineer. Explain what the user's code or technical snippet does concisely in Simplified Chinese."),
        new("fix_grammar", "纠错与改写", "You are a careful editor. Fix grammar, spelling, and awkward phrasing while preserving meaning and original language. Output ONLY the corrected text without explanation."),
        new("dictionary", "词典释义", "You are a concise bilingual dictionary. For the given word or short phrase, output in Simplified Chinese: 1) part of speech & pronunciation (IPA), 2) core meanings, 3) 1-2 short example sentences with Chinese translation.")
    ];

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        ConnectTimeout = TimeSpan.FromSeconds(5),
        AutomaticDecompression = System.Net.DecompressionMethods.All
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private readonly string _repoRoot;
    private readonly RollingLogger _logger;
    private readonly HttpClient _http;
    private readonly string? _vaultPathOverride;
    private readonly string? _cooldownPathOverride;
    private readonly string? _cachePathOverride;
    private readonly bool _allowEnvFallback;

    public TranslationEngine(
        string repoRoot,
        HttpClient? httpClient = null,
        RollingLogger? logger = null,
        string? vaultPathOverride = null,
        string? cooldownPathOverride = null,
        bool? allowEnvFallback = null,
        string? cachePathOverride = null)
    {
        _repoRoot = RepoLocator.CanonicalizePath(repoRoot);
        _http = httpClient ?? SharedHttp;
        _logger = logger ?? new RollingLogger(Path.Combine(RepoLocator.GetLocalAppDataRoot(), "translate.log"));
        _vaultPathOverride = vaultPathOverride;
        _cooldownPathOverride = cooldownPathOverride;
        _cachePathOverride = cachePathOverride
            ?? (vaultPathOverride != null
                ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(vaultPathOverride)) ?? RepoLocator.GetLocalAppDataRoot(), "translate-cache-test.json")
                : null);
        _allowEnvFallback = allowEnvFallback ?? (vaultPathOverride == null);
    }

    private string? ResolveSecret(string key, string? envVarName = null) =>
        CredentialStore.ResolveSecret(key, envVarName, _vaultPathOverride, _allowEnvFallback);

    public string ConfigPath => Path.Combine(_repoRoot, "tools", "translate", "config.toml");

    public static (string Source, string Target) ResolveDirection(string text, string sourcePref, string targetPref)
    {
        string src = NormalizeLang(sourcePref);
        string tgt = NormalizeLang(targetPref);

        if (src == "auto")
        {
            int zh = 0, en = 0;
            foreach (char c in text)
            {
                if (c is >= '\u4E00' and <= '\u9FFF') zh++;
                else if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')) en++;
            }
            src = zh >= en && zh > 0 ? "zh" : "en";
        }
        if (tgt == "auto")
            tgt = src == "zh" ? "en" : "zh";

        return (src, tgt);
    }

    public static string NormalizeLang(string? lang) =>
        (lang?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "auto" => "auto",
            "zh" or "zh-cn" or "zh-hans" or "zh-tw" or "zh-hant" => "zh",
            "en" or "en-us" or "en-gb" => "en",
            _ => "auto"
        };

    public async Task<TranslationOutcome> TranslateAsync(
        string text,
        string? sourceOverride = null,
        string? targetOverride = null,
        CancellationToken ct = default) =>
        await TranslateWithProgressAsync(text, sourceOverride, targetOverride, null, null, null, ct);

    private TranslationRouteTrace? CreateRouteTrace(string? traceFilePath, string? requestId, string? resumeFilePath, string? progressOutputFile)
    {
        if (string.IsNullOrWhiteSpace(traceFilePath) || string.IsNullOrWhiteSpace(requestId))
            return null;
        try
        {
            string fullTrace = Path.GetFullPath(traceFilePath);
            string[] reserved = [ConfigPath, resumeFilePath ?? "", progressOutputFile ?? ""];
            foreach (string res in reserved)
            {
                if (!string.IsNullOrWhiteSpace(res) && string.Equals(fullTrace, Path.GetFullPath(res), StringComparison.OrdinalIgnoreCase))
                    return null;
            }
            return new TranslationRouteTrace(fullTrace, requestId);
        }
        catch
        {
            return null;
        }
    }


    private async Task<TranslationOutcome> TranslateSingleAsync(
        string trimmed,
        string src,
        string tgt,
        string primary,
        bool fallbackWithoutCreds,
        bool fallbackOnAuth,
        double timeoutSec,
        int maxCacheFiles,
        TomlDocumentStore.TomlDocument cfg,
        CancellationToken ct,
        TranslationRouteTrace? trace = null)
    {
        var chain = BuildEngineChain(primary, cfg);
        string? lastError = null;
        string? fallbackFrom = null;
        string? fallbackReason = null;
        foreach (string engine in chain)
        {
            if (TryReadCache(engine, src, tgt, trimmed, out string cached))
            {
                trace?.Record(engine, "cached");
                return new TranslationOutcome(true, cached, engine, src, tgt, true, FallbackFrom: engine != primary ? (fallbackFrom ?? primary) : null, FallbackReason: engine != primary ? fallbackReason : null);
            }

            string? cooldownFp = fallbackOnAuth ? ComputeAuthCooldownFingerprint(engine, cfg) : null;
            if (cooldownFp != null && IsAuthCooldownActive(cooldownFp))
            {
                lastError = "auth_cooldown";
                fallbackFrom ??= engine;
                fallbackReason ??= "auth";
                trace?.Record(engine, "skipped", 0, "cooldown");
                _logger.Warn($"engine={engine} skipped due to auth_cooldown");
                continue;
            }

            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(timeoutSec));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                string translated = engine switch
                {
                    "tencent" => await TranslateTencentAsync(trimmed, src, tgt, cfg, reqCts.Token),
                    "aliyun" => await TranslateAliyunAsync(trimmed, src, tgt, cfg, reqCts.Token),
                    "google_gtx" or "google" => await TranslateGoogleGtxAsync(trimmed, src, tgt, reqCts.Token),
                    "openai" or "llm" or "ollama" => await TranslateOpenAiCompatibleAsync(trimmed, src, tgt, cfg, reqCts.Token),
                    _ => throw new InvalidOperationException($"unsupported_engine:{engine}")
                };
                sw.Stop();
                trace?.Record(engine, "ok", sw.ElapsedMilliseconds);

                if (cooldownFp != null)
                    ClearAuthCooldown(cooldownFp);
                WriteCache(engine, src, tgt, trimmed, translated, maxCacheFiles);
                return new TranslationOutcome(true, translated, engine, src, tgt, false, FallbackFrom: engine != primary ? (fallbackFrom ?? primary) : null, FallbackReason: engine != primary ? fallbackReason : null);
            }
            catch (MissingCredentialsException)
            {
                sw.Stop();
                trace?.Record(engine, "skipped", 0, "credentials");
                if (!fallbackWithoutCreds)
                    return new TranslationOutcome(false, "", engine, src, tgt, false, "credentials_missing", "翻译服务尚未配置密钥");
                lastError = "credentials_missing";
                fallbackFrom ??= engine;
                fallbackReason ??= "credentials";
                continue;
            }
            catch (AuthFailedException)
            {
                sw.Stop();
                trace?.Record(engine, "failed", sw.ElapsedMilliseconds, "auth");
                if (!fallbackOnAuth)
                    return new TranslationOutcome(false, "", engine, src, tgt, false, "auth_failed", "翻译密钥无效或鉴权失败");
                if (cooldownFp != null)
                    RecordAuthCooldown(cooldownFp);
                lastError = "auth_failed";
                fallbackFrom ??= engine;
                fallbackReason ??= "auth";
                continue;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                sw.Stop();
                trace?.Record(engine, "failed", sw.ElapsedMilliseconds, "timeout");
                lastError = "timeout";
                fallbackFrom ??= engine;
                fallbackReason ??= "timeout";
                _logger.Warn($"engine={engine} failed kind=timeout");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sw.Stop();
                trace?.Record(engine, "failed", sw.ElapsedMilliseconds, TranslationRouteTrace.ClassifyFailureKind(ex));
                lastError = ex.GetType().Name;
                fallbackFrom ??= engine;
                fallbackReason ??= "network";
                _logger.Warn($"engine={engine} failed kind={lastError}");
            }
        }

        return new TranslationOutcome(false, "", primary, src, tgt, false, lastError ?? "network", "翻译服务暂时不可用");
    }


    private static List<string> BuildEngineChain(string primary, TomlDocumentStore.TomlDocument cfg)
    {
        var chain = new List<string> { primary };
        if (!string.IsNullOrWhiteSpace(cfg.GetString("openai.base_url", "")) && !chain.Contains("openai"))
            chain.Add("openai");
        if (!chain.Contains("google_gtx"))
            chain.Add("google_gtx");
        return chain;
    }


    private static string Sha256Hex(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private sealed class MissingCredentialsException : Exception { }
    private sealed class AuthFailedException(string msg) : Exception(msg) { }

    [GeneratedRegex(@"^[\d\s\p{P}\p{S}]+$")]
    private static partial Regex SymbolsOrDigitsOnlyRegex();
}
