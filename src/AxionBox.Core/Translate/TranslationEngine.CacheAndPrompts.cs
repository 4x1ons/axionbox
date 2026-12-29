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
    public IReadOnlyList<AiPromptPreset> GetAiPromptPresets() =>
        GetAiPromptPresets(TomlDocumentStore.LoadFile(ConfigPath));

    public static IReadOnlyList<AiPromptPreset> BuiltInAiPresets => BuiltInPresets;

    public static void SaveAiPromptPresets(string repoRoot, IReadOnlyList<AiPromptPreset> customPresets)
    {
        string cfgPath = Path.Combine(RepoLocator.CanonicalizePath(repoRoot), "tools", "translate", "config.toml");
        byte[] raw = File.Exists(cfgPath) ? AtomicFile.ReadBytesBounded(cfgPath, 256 * 1024) : [];
        var doc = TomlDocumentStore.Parse(raw);

        // Preserve non-ai_prompts lines verbatim and rewrite [ai_prompts] cleanly.
        bool hasBom = raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
        string text = Encoding.UTF8.GetString(raw, hasBom ? 3 : 0, raw.Length - (hasBom ? 3 : 0));
        string nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var keptLines = new List<string>();
        bool inAiPrompts = false;
        foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith('['))
            {
                inAiPrompts = string.Equals(trimmed, "[ai_prompts]", StringComparison.OrdinalIgnoreCase);
                if (inAiPrompts) continue;
            }
            if (inAiPrompts) continue;
            keptLines.Add(line);
        }

        while (keptLines.Count > 0 && string.IsNullOrWhiteSpace(keptLines[^1]))
            keptLines.RemoveAt(keptLines.Count - 1);

        if (customPresets.Count > 0)
        {
            if (keptLines.Count > 0) keptLines.Add("");
            keptLines.Add("[ai_prompts]");
            foreach (var p in customPresets)
            {
                string id = p.Id.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(p.SystemPrompt))
                    continue;
                string label = string.IsNullOrWhiteSpace(p.Label) ? id : p.Label.Trim().Replace('|', '/');
                string val = $"{label} | {p.SystemPrompt.Trim()}";
                keptLines.Add($"{id} = {TomlDocumentStore.SerializeValue(val)}");
            }
        }

        var enc = new UTF8Encoding(hasBom);
        string body = string.Join(nl, keptLines) + nl;
        byte[] pre = enc.GetPreamble();
        byte[] content = enc.GetBytes(body);
        byte[] outBytes = new byte[pre.Length + content.Length];
        Buffer.BlockCopy(pre, 0, outBytes, 0, pre.Length);
        Buffer.BlockCopy(content, 0, outBytes, pre.Length, content.Length);
        _ = doc;
        AtomicFile.WriteBytesAtomic(cfgPath, outBytes);
    }

    public static void ResetAiPromptPresets(string repoRoot) => SaveAiPromptPresets(repoRoot, []);

    public Dictionary<string, string> LoadGlossary()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] paths =
        [
            Path.Combine(_repoRoot, "tools", "translate", "glossary.toml"),
            Path.Combine(RepoLocator.GetLocalAppDataRoot(), "glossary.toml")
        ];
        foreach (string p in paths)
        {
            if (!File.Exists(p)) continue;
            try
            {
                var doc = TomlDocumentStore.LoadFile(p);
                foreach (var (k, e) in doc.Entries)
                {
                    if (e.Value is string v && !string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
                        map[k.Trim()] = v.Trim();
                }
            }
            catch { }
        }
        return map;
    }

    private string BuildGlossaryHint(string inputText)
    {
        var glossary = LoadGlossary();
        if (glossary.Count == 0 || string.IsNullOrWhiteSpace(inputText))
            return "";
        var hits = glossary
            .Where(kv => inputText.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
            .Take(20)
            .Select(kv => $"- {kv.Key} => {kv.Value}")
            .ToArray();
        return hits.Length == 0
            ? ""
            : "\nApply these preferred terminology translations when relevant:\n" + string.Join("\n", hits);
    }

    public static IReadOnlyList<AiPromptPreset> GetAiPromptPresets(TomlDocumentStore.TomlDocument cfg)
    {
        var list = new List<AiPromptPreset>(BuiltInPresets);
        var indexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < list.Count; i++)
            indexById[list[i].Id] = i;

        const string prefix = "ai_prompts.";
        foreach (var (key, entry) in cfg.Entries)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal) || entry.Value is not string raw)
                continue;
            string id = key[prefix.Length..].Trim().ToLowerInvariant();
            string trimmed = raw.Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(trimmed))
                continue;

            string label = id;
            string prompt = trimmed;
            int bar = trimmed.IndexOf('|');
            if (bar > 0 && bar < trimmed.Length - 1)
            {
                string maybeLabel = trimmed[..bar].Trim();
                string maybePrompt = trimmed[(bar + 1)..].Trim();
                if (!string.IsNullOrEmpty(maybeLabel) && !string.IsNullOrEmpty(maybePrompt))
                {
                    label = maybeLabel;
                    prompt = maybePrompt;
                }
            }

            var preset = new AiPromptPreset(id, label, prompt);
            if (indexById.TryGetValue(id, out int idx))
                list[idx] = preset;
            else
            {
                indexById[id] = list.Count;
                list.Add(preset);
            }
        }
        return list;
    }


    private string CooldownPath => _cooldownPathOverride ?? Path.Combine(RepoLocator.GetLocalAppDataRoot(), "translate-auth-cooldown.json");

    private string? ComputeAuthCooldownFingerprint(string engine, TomlDocumentStore.TomlDocument cfg)
    {
        return engine switch
        {
            "tencent" => BuildFp(engine,
                ResolveSecret("tencent.secret_id", "TENCENTCLOUD_SECRET_ID"),
                SanitizeHost(cfg.GetString("tencent.endpoint", "tmt.tencentcloudapi.com")),
                cfg.GetString("tencent.region", "ap-shanghai"),
                cfg.GetInt("tencent.project_id", 0).ToString()),
            "aliyun" => BuildFp(engine,
                ResolveSecret("aliyun.access_key_id", "ALIBABA_CLOUD_ACCESS_KEY_ID")
                    ?? ResolveSecret("aliyun.access_key_id", "ALIYUN_ACCESS_KEY_ID"),
                SanitizeHost(cfg.GetString("aliyun.endpoint", "mt.cn-hangzhou.aliyuncs.com")),
                "", ""),
            "openai" or "llm" or "ollama" => BuildFp("openai",
                ResolveSecret("openai.api_key", "OPENAI_API_KEY"),
                cfg.GetString("openai.base_url", "").TrimEnd('/'),
                cfg.GetString("openai.model", "translategemma"),
                ""),
            _ => null
        };

        static string? BuildFp(string eng, string? credId, string endpoint, string region, string extra)
        {
            if (string.IsNullOrWhiteSpace(credId) && eng != "openai") return null;
            return Sha256Hex($"{eng}|{credId ?? ""}|{endpoint}|{region}|{extra}");
        }
    }

    private bool IsAuthCooldownActive(string fingerprint)
    {
        try
        {
            if (!File.Exists(CooldownPath)) return false;
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(CooldownPath, 16384));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty(fingerprint, out var untilEl) || !untilEl.TryGetInt64(out long untilUnix))
                return false;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return now < untilUnix && untilUnix <= now + AuthCooldownSeconds + 5;
        }
        catch { return false; }
    }

    private void RecordAuthCooldown(string fingerprint)
    {
        try
        {
            var dict = LoadCooldownDict();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            dict[fingerprint] = now + AuthCooldownSeconds;
            PruneAndSaveCooldown(dict, now);
        }
        catch { }
    }

    private void ClearAuthCooldown(string fingerprint)
    {
        try
        {
            if (!File.Exists(CooldownPath)) return;
            var dict = LoadCooldownDict();
            if (dict.Remove(fingerprint))
                PruneAndSaveCooldown(dict, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        catch { }
    }

    private Dictionary<string, long> LoadCooldownDict()
    {
        var dict = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!File.Exists(CooldownPath)) return dict;
        try
        {
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(CooldownPath, 16384));
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out long v))
                        dict[prop.Name] = v;
                }
            }
        }
        catch { }
        return dict;
    }

    private void PruneAndSaveCooldown(Dictionary<string, long> dict, long now)
    {
        foreach (string expired in dict.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
            dict.Remove(expired);
        AtomicFile.WriteTextAtomic(CooldownPath, JsonSerializer.Serialize(dict));
    }

    private string CachePath => _cachePathOverride ?? Path.Combine(RepoLocator.GetLocalAppDataRoot(), "translate-cache-v2.json");

    private bool TryReadCache(string engine, string src, string tgt, string text, out string value)
    {
        value = "";
        try
        {
            if (!File.Exists(CachePath)) return false;
            string key = Sha256Hex($"{engine}|{src}|{tgt}|{text}");
            using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(CachePath, 2 * 1024 * 1024));
            if (doc.RootElement.TryGetProperty(key, out var entry))
            {
                if (entry.ValueKind == JsonValueKind.String)
                    value = entry.GetString() ?? "";
                else if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("v", out var vEl) && vEl.ValueKind == JsonValueKind.String)
                    value = vEl.GetString() ?? "";
                return !string.IsNullOrEmpty(value);
            }
        }
        catch { }
        return false;
    }

    private void WriteCache(string engine, string src, string tgt, string text, string translated, int maxEntries = 500)
    {
        using var mutex = new Mutex(false, "Local\\AxionBox-TranslateCache");
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) return;

            var dict = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
            if (File.Exists(CachePath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(AtomicFile.ReadTextBounded(CachePath, 2 * 1024 * 1024));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Value.ValueKind == JsonValueKind.String)
                                dict[prop.Name] = new CacheEntry(prop.Value.GetString() ?? "", 0);
                            else if (prop.Value.ValueKind == JsonValueKind.Object
                                && prop.Value.TryGetProperty("v", out var vEl) && vEl.ValueKind == JsonValueKind.String)
                            {
                                long ts = prop.Value.TryGetProperty("t", out var tEl) && tEl.TryGetInt64(out long tVal) ? tVal : 0;
                                dict[prop.Name] = new CacheEntry(vEl.GetString() ?? "", ts);
                            }
                        }
                    }
                }
                catch { }
            }

            string cacheKey = Sha256Hex($"{engine}|{src}|{tgt}|{text}");
            dict[cacheKey] = new CacheEntry(translated, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

            if (dict.Count > maxEntries)
            {
                int removeCount = dict.Count - Math.Max(1, (int)(maxEntries * 0.8));
                foreach (string oldKey in dict.OrderBy(kv => kv.Value.Timestamp).Take(removeCount).Select(kv => kv.Key).ToList())
                    dict.Remove(oldKey);
            }

            var serialized = dict.ToDictionary(kv => kv.Key, kv => new { v = kv.Value.Value, t = kv.Value.Timestamp }, StringComparer.Ordinal);
            AtomicFile.WriteTextAtomic(CachePath, JsonSerializer.Serialize(serialized));
        }
        catch { }
        finally
        {
            if (acquired)
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private sealed record CacheEntry(string Value, long Timestamp);
}
