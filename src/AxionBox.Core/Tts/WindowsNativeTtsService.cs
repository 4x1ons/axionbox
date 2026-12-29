using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AxionBox.Core.Config;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace AxionBox.Core.Tts;

public sealed record TtsVoiceInfo(string Id, string DisplayName, string Language, string Gender);
public sealed record TtsSegment(string Text, bool IsChinese);
public sealed record TtsCacheStats(int FileCount, long TotalBytes);

/// <summary>
/// Zero-dependency native .NET 10 WinRT OneCore TTS service with instant Win32 PlaySoundW cancellation.
/// </summary>
public static partial class WindowsNativeTtsService
{
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;
    private const uint SND_SYNC = 0x0000;

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern bool PlaySoundW(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    public static IReadOnlyList<TtsVoiceInfo> ListVoices()
    {
        try
        {
            var result = new List<TtsVoiceInfo>();
            foreach (var v in SpeechSynthesizer.AllVoices)
            {
                result.Add(new TtsVoiceInfo(v.Id, v.DisplayName, v.Language, v.Gender.ToString()));
            }
            return result;
        }
        catch
        {
            return [];
        }
    }

    public static IReadOnlyList<TtsSegment> SegmentByLanguage(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var segments = new List<TtsSegment>();
        var current = new StringBuilder();
        bool? currentIsZh = null;
        var pendingNeutral = new StringBuilder();

        foreach (char ch in text)
        {
            bool isZh = IsCjk(ch);
            bool isEn = (ch is >= 'A' and <= 'Z') || (ch is >= 'a' and <= 'z');

            if (isZh || isEn)
            {
                if (currentIsZh == null)
                {
                    currentIsZh = isZh;
                    if (pendingNeutral.Length > 0)
                    {
                        current.Append(pendingNeutral);
                        pendingNeutral.Clear();
                    }
                }
                else if (currentIsZh.Value != isZh)
                {
                    string flushed = current.ToString().Trim();
                    if (!string.IsNullOrEmpty(flushed))
                        segments.Add(new TtsSegment(flushed, currentIsZh.Value));
                    current.Clear();
                    currentIsZh = isZh;
                    if (pendingNeutral.Length > 0)
                    {
                        current.Append(pendingNeutral);
                        pendingNeutral.Clear();
                    }
                }
                current.Append(ch);
            }
            else
            {
                if (currentIsZh != null)
                {
                    current.Append(ch);
                }
                else
                {
                    pendingNeutral.Append(ch);
                }
            }
        }

        if (currentIsZh != null)
        {
            string flushed = current.ToString().Trim();
            if (!string.IsNullOrEmpty(flushed))
                segments.Add(new TtsSegment(flushed, currentIsZh.Value));
        }

        return segments;
    }

    public static string BuildSsml(string text, string lang, string rate, string pitch, string volume)
    {
        string safeLang = string.IsNullOrWhiteSpace(lang) ? "en-US" : lang.Trim();
        string safeRate = ClampPercent(rate, -50, 100, "+0%");
        string safePitch = ClampHertz(pitch, -50, 50, "+0Hz");
        string safeVolume = ClampPercent(volume, -50, 50, "+0%");
        string escaped = SecurityElement.Escape(text ?? "") ?? "";
        return $"<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"{SecurityElement.Escape(safeLang)}\">"
            + $"<prosody rate=\"{safeRate}\" pitch=\"{safePitch}\" volume=\"{safeVolume}\">{escaped}</prosody></speak>";
    }

    public static async Task<byte[]> SynthesizeWavAsync(
        string text,
        string? voiceName,
        string rate,
        string pitch,
        string volume,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var synth = new SpeechSynthesizer();
        var voice = MatchVoice(voiceName);
        if (voice != null)
            synth.Voice = voice;

        string lang = voice?.Language ?? (SegmentByLanguage(text).FirstOrDefault()?.IsChinese == true ? "zh-CN" : "en-US");
        string ssml = BuildSsml(text, lang, rate, pitch, volume);
        using SpeechSynthesisStream stream = await synth.SynthesizeSsmlToStreamAsync(ssml).AsTask(ct);
        using var reader = new DataReader(stream);
        uint size = (uint)stream.Size;
        await reader.LoadAsync(size).AsTask(ct);
        byte[] bytes = new byte[size];
        reader.ReadBytes(bytes);
        return bytes;
    }

    public static string ResolveEffectiveEngine(string configuredEngine, string? voiceName, IReadOnlyList<TtsVoiceInfo> localVoices)
    {
        string eng = (configuredEngine ?? "auto").Trim().ToLowerInvariant();
        if (eng is "winrt" or "edge" or "sherpa")
            return eng;
        if (localVoices.Count == 0)
            return "edge";
        if (string.IsNullOrWhiteSpace(voiceName))
            return "winrt";
        string needle = voiceName.Trim();
        bool matched = localVoices.Any(v =>
            v.DisplayName.Equals(needle, StringComparison.OrdinalIgnoreCase)
            || v.Id.Equals(needle, StringComparison.OrdinalIgnoreCase)
            || v.DisplayName.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || v.Id.Contains(needle, StringComparison.OrdinalIgnoreCase));
        return matched ? "winrt" : "edge";
    }

    public static void StopPlayback()
    {
        try { PlaySoundW(IntPtr.Zero, IntPtr.Zero, 0); } catch { }
        EdgeNeuralTtsClient.StopMp3Playback();
    }

    public static string GetDefaultCacheDir() =>
        Path.Combine(RepoLocator.GetLocalAppDataRoot(), "tts-cache");

    public static TtsCacheStats GetAudioCacheStats(string? cacheDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(cacheDir) ? GetDefaultCacheDir() : cacheDir;
        try
        {
            if (!Directory.Exists(dir)) return new TtsCacheStats(0, 0);
            int count = 0;
            long total = 0;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
            {
                if (f.Name.Contains(".tmp.", StringComparison.OrdinalIgnoreCase)) continue;
                if (!f.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
                    && !f.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) continue;
                count++;
                total += f.Length;
            }
            return new TtsCacheStats(count, total);
        }
        catch { return new TtsCacheStats(0, 0); }
    }

    public static int ClearAudioCache(string? cacheDir = null)
    {
        string dir = string.IsNullOrWhiteSpace(cacheDir) ? GetDefaultCacheDir() : cacheDir;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            int deleted = 0;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
            {
                if (f.Name.Contains(".tmp.", StringComparison.OrdinalIgnoreCase)) continue;
                if (!f.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
                    && !f.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) continue;
                try { f.Delete(); deleted++; } catch { }
            }
            return deleted;
        }
        catch { return 0; }
    }

    public static string ComputeCacheKey(string engine, string voice, string rate, string pitch, string volume, string text)
    {
        string raw = $"{engine}|{voice}|{rate}|{pitch}|{volume}|{text}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    public static byte[]? TryReadAudioCache(string cacheDir, string key, string ext)
    {
        const int maxBytes = 8 * 1024 * 1024;
        try
        {
            string normalizedExt = ext.StartsWith('.') ? ext : "." + ext;
            string path = Path.Combine(cacheDir, key + normalizedExt);
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > maxBytes) return null;
            byte[] data = File.ReadAllBytes(path);
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }
            return data;
        }
        catch { return null; }
    }

    public static void WriteAudioCache(string cacheDir, string key, string ext, byte[] bytes, int maxFiles = 2000, int maxSizeMb = 100)
    {
        if (bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024) return;
        try
        {
            Directory.CreateDirectory(cacheDir);
            string normalizedExt = ext.StartsWith('.') ? ext : "." + ext;
            string target = Path.Combine(cacheDir, key + normalizedExt);
            string tmp = $"{target}.tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, target, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }

            PruneAudioCacheLru(cacheDir, Math.Clamp(maxFiles, 1, 100000), Math.Clamp(maxSizeMb, 1, 10240) * 1024L * 1024L);
        }
        catch { }
    }

    private static void PruneAudioCacheLru(string cacheDir, int maxFiles, long maxTotalBytes)
    {
        try
        {
            var files = new DirectoryInfo(cacheDir)
                .EnumerateFiles()
                .Where(f => !f.Name.Contains(".tmp.", StringComparison.OrdinalIgnoreCase)
                    && (f.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
                        || f.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            long total = 0;
            for (int i = 0; i < files.Count; i++)
            {
                total += files[i].Length;
                if (i >= maxFiles || total > maxTotalBytes)
                {
                    try { files[i].Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    internal static void PlayWavSync(byte[] wavBytes)
    {
        var handle = GCHandle.Alloc(wavBytes, GCHandleType.Pinned);
        try
        {
            PlaySoundW(handle.AddrOfPinnedObject(), IntPtr.Zero, SND_MEMORY | SND_SYNC | SND_NODEFAULT);
        }
        finally
        {
            handle.Free();
        }
    }

    private static VoiceInformation? MatchVoice(string? requested)
    {
        var all = SpeechSynthesizer.AllVoices;
        if (all.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            string needle = requested.Trim();
            var exact = all.FirstOrDefault(v =>
                v.DisplayName.Equals(needle, StringComparison.OrdinalIgnoreCase)
                || v.Id.Equals(needle, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            var partial = all.FirstOrDefault(v =>
                v.DisplayName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || v.Id.Contains(needle, StringComparison.OrdinalIgnoreCase));
            if (partial != null) return partial;
        }
        return null;
    }

    private static bool IsCjk(char ch) =>
        (ch is >= '\u3400' and <= '\u4DBF')
        || (ch is >= '\u4E00' and <= '\u9FFF')
        || (ch is >= '\uF900' and <= '\uFAFF');

    private static string ClampPercent(string raw, int min, int max, string fallback)
    {
        var m = SignedIntRegex().Match(raw ?? "");
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out int val))
            return fallback;
        val = Math.Clamp(val, min, max);
        return val >= 0 ? $"+{val}%" : $"{val}%";
    }

    private static string ClampHertz(string raw, int min, int max, string fallback)
    {
        var m = SignedIntRegex().Match(raw ?? "");
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out int val))
            return fallback;
        val = Math.Clamp(val, min, max);
        return val >= 0 ? $"+{val}Hz" : $"{val}Hz";
    }

    [GeneratedRegex(@"^\s*([+-]?\d+)")]
    private static partial Regex SignedIntRegex();
}

public sealed class NativeTtsPlayer : IDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    public void Stop()
    {
        CancellationTokenSource? prev;
        lock (_gate)
        {
            prev = _activeCts;
            _activeCts = null;
        }
        try { prev?.Cancel(); } catch { }
        try { prev?.Dispose(); } catch { }
        WindowsNativeTtsService.StopPlayback();
    }

    public Task StartSpeakBackground(string repoRoot, string text)
    {
        CancellationToken ct;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try { _activeCts?.Cancel(); } catch { }
            try { _activeCts?.Dispose(); } catch { }
            WindowsNativeTtsService.StopPlayback();
            _activeCts = new CancellationTokenSource();
            ct = _activeCts.Token;
        }
        return Task.Run(() => SpeakAsync(repoRoot, text, ct), ct);
    }

    public async Task SpeakAsync(string repoRoot, string text, CancellationToken ct = default, string? engineOverride = null)
    {
        var segments = WindowsNativeTtsService.SegmentByLanguage(text);
        if (segments.Count == 0) return;

        var (enginePref, zhVoice, enVoice, rate, pitch, volume, maxFiles, maxSizeMb) = LoadTtsOptions(repoRoot);
        string effectivePref = string.IsNullOrWhiteSpace(engineOverride) ? enginePref : engineOverride.Trim();
        var localVoices = WindowsNativeTtsService.ListVoices();
        string cacheDir = WindowsNativeTtsService.GetDefaultCacheDir();

        foreach (var seg in segments)
        {
            ct.ThrowIfCancellationRequested();
            string? voice = seg.IsChinese ? zhVoice : enVoice;
            string effective = WindowsNativeTtsService.ResolveEffectiveEngine(effectivePref, voice, localVoices);
            if (effective == "edge")
            {
                string edgeVoice = !string.IsNullOrWhiteSpace(voice) && voice.Contains("Neural", StringComparison.OrdinalIgnoreCase)
                    ? voice
                    : (seg.IsChinese ? EdgeNeuralTtsClient.DefaultZhVoice : EdgeNeuralTtsClient.DefaultEnVoice);
                string key = WindowsNativeTtsService.ComputeCacheKey("edge", edgeVoice, rate, pitch, volume, seg.Text);
                byte[]? mp3 = WindowsNativeTtsService.TryReadAudioCache(cacheDir, key, ".mp3");
                if (mp3 == null)
                {
                    mp3 = await EdgeNeuralTtsClient.SynthesizeMp3Async(seg.Text, edgeVoice, rate, pitch, volume, ct);
                    WindowsNativeTtsService.WriteAudioCache(cacheDir, key, ".mp3", mp3, maxFiles, maxSizeMb);
                }
                ct.ThrowIfCancellationRequested();
                EdgeNeuralTtsClient.PlayMp3Sync(mp3, ct);
                continue;
            }
            try
            {
                string voiceKey = voice ?? "";
                string key = WindowsNativeTtsService.ComputeCacheKey("winrt", voiceKey, rate, pitch, volume, seg.Text);
                byte[]? wav = WindowsNativeTtsService.TryReadAudioCache(cacheDir, key, ".wav");
                if (wav == null)
                {
                    wav = await WindowsNativeTtsService.SynthesizeWavAsync(seg.Text, voice, rate, pitch, volume, ct);
                    WindowsNativeTtsService.WriteAudioCache(cacheDir, key, ".wav", wav, maxFiles, maxSizeMb);
                }
                ct.ThrowIfCancellationRequested();
                WindowsNativeTtsService.PlayWavSync(wav);
            }
            catch when (!ct.IsCancellationRequested && effectivePref.Equals("auto", StringComparison.OrdinalIgnoreCase))
            {
                string edgeVoice = seg.IsChinese ? EdgeNeuralTtsClient.DefaultZhVoice : EdgeNeuralTtsClient.DefaultEnVoice;
                string key = WindowsNativeTtsService.ComputeCacheKey("edge", edgeVoice, rate, pitch, volume, seg.Text);
                byte[]? mp3 = WindowsNativeTtsService.TryReadAudioCache(cacheDir, key, ".mp3");
                if (mp3 == null)
                {
                    mp3 = await EdgeNeuralTtsClient.SynthesizeMp3Async(seg.Text, edgeVoice, rate, pitch, volume, ct);
                    WindowsNativeTtsService.WriteAudioCache(cacheDir, key, ".mp3", mp3, maxFiles, maxSizeMb);
                }
                ct.ThrowIfCancellationRequested();
                EdgeNeuralTtsClient.PlayMp3Sync(mp3, ct);
            }
        }
    }

    private static (string Engine, string? ZhVoice, string? EnVoice, string Rate, string Pitch, string Volume, int MaxFiles, int MaxSizeMb) LoadTtsOptions(string repoRoot)
    {
        string engine = "auto";
        string? zhVoice = null;
        string? enVoice = null;
        string rate = "+0%";
        string pitch = "+0Hz";
        string volume = "+0%";
        int maxFiles = 2000;
        int maxSizeMb = 100;

        try
        {
            string cfgPath = Path.Combine(repoRoot, "tools", "tts", "config.toml");
            if (File.Exists(cfgPath))
            {
                var cfg = TomlDocumentStore.LoadFile(cfgPath);
                engine = cfg.GetString("engine", "auto");
                zhVoice = cfg.GetString("zh_voice", "");
                enVoice = cfg.GetString("en_voice", "");
                rate = cfg.GetString("rate", "+0%");
                pitch = cfg.GetString("pitch", "+0Hz");
                volume = cfg.GetString("volume", "+0%");
                maxFiles = Math.Clamp((int)cfg.GetInt("cache.max_files", 2000), 1, 100000);
                maxSizeMb = Math.Clamp((int)cfg.GetInt("cache.max_size_mb", 100), 1, 10240);
            }
        }
        catch { }

        try
        {
            string prefPath = Path.Combine(repoRoot, ".axionbox-state", "preferences.json");
            if (File.Exists(prefPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(prefPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("tts", out var tts) && tts.ValueKind == JsonValueKind.Object)
                {
                    if (tts.TryGetProperty("engine", out var eng) && eng.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(eng.GetString()))
                        engine = eng.GetString()!;
                    if (tts.TryGetProperty("zh_voice", out var zv) && zv.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(zv.GetString()))
                        zhVoice = zv.GetString();
                    if (tts.TryGetProperty("en_voice", out var ev) && ev.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ev.GetString()))
                        enVoice = ev.GetString();
                    if (tts.TryGetProperty("rate", out var r) && r.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(r.GetString()))
                        rate = r.GetString()!;
                    if (tts.TryGetProperty("pitch", out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
                        pitch = p.GetString()!;
                    if (tts.TryGetProperty("volume", out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()))
                        volume = v.GetString()!;
                }
            }
        }
        catch { }

        return (engine, zhVoice, enVoice, rate, pitch, volume, maxFiles, maxSizeMb);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
