using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AxionBox.Core.SystemInfra;
using AxionBox.Core.Tts;

namespace AxionBox.Core.Ops;

/// <summary>
/// Pure C# privacy-safe support bundle exporter producing a bounded, strictly allowlisted ZIP.
/// Never overwrites an existing destination and never includes raw logs, user text, or secrets.
/// </summary>
public static partial class SupportBundleService
{
    private const int MaxLogTailBytes = 128 * 1024;

    [GeneratedRegex(@"^\[\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\] metric id=\d{1,10} status=(ok|partial|failed|cancelled|timeout) elapsed_ms=(\d{1,7}) engine=(tencent|aliyun|google_gtx|mymemory|openai|ollama|llm|identity|mixed|unknown) cached=([01]) fallback=(none|credentials|auth|timeout|network|too_long) total=(\d{1,3}) completed=(\d{1,3}) failed=(\d{1,3}) resumed=(\d{1,3})$")]
    private static partial Regex MetricRegex();

    [GeneratedRegex(@"^\[(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)\] engine-route id=(\d{1,10}) engine=(tencent|aliyun|google_gtx|mymemory|openai|ollama|llm) calls=(\d{1,3}) failed=(\d{1,3}) cached=(\d{1,3}) skipped=(\d{1,3}) elapsed_ms=(\d{1,7}) kind=(none|credentials|cooldown|auth|timeout|tls|http|network|response|too_long|internal)$")]
    private static partial Regex RouteRegex();

    public static string CollectDiagnosticsSummaryJson(string repoRoot)
    {
        string logPath = Path.Combine(repoRoot, "tools", "translate", "translate.log");
        string tail = ReadBoundedTail(logPath, MaxLogTailBytes);

        var elapsedSamples = new List<int>();
        var statusCounts = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["ok"] = 0,
            ["partial"] = 0,
            ["failed"] = 0,
            ["cancelled"] = 0,
            ["timeout"] = 0
        };
        int cacheHits = 0;
        int fallbackRequests = 0;
        int resumedSegments = 0;
        var lastEngineRoutes = new Dictionary<string, object>(StringComparer.Ordinal);
        var lastEngineFailures = new Dictionary<string, object>(StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(tail))
        {
            foreach (string rawLine in tail.Split('\n'))
            {
                string line = rawLine.TrimEnd('\r');
                var mm = MetricRegex().Match(line);
                if (mm.Success)
                {
                    string status = mm.Groups[1].Value;
                    int elapsed = int.Parse(mm.Groups[2].Value);
                    bool cached = mm.Groups[4].Value == "1";
                    string fallback = mm.Groups[5].Value;
                    int total = int.Parse(mm.Groups[6].Value);
                    int completed = int.Parse(mm.Groups[7].Value);
                    int failed = int.Parse(mm.Groups[8].Value);
                    int resumed = int.Parse(mm.Groups[9].Value);

                    if (elapsed <= 7_200_000 && total >= 1 && total <= 200 && completed + failed <= total && resumed <= completed)
                    {
                        elapsedSamples.Add(elapsed);
                        statusCounts[status] = statusCounts.GetValueOrDefault(status) + 1;
                        if (status == "ok" && cached) cacheHits++;
                        if (status is "ok" or "partial" && fallback != "none") fallbackRequests++;
                        resumedSegments += resumed;
                    }
                    continue;
                }

                var rm = RouteRegex().Match(line);
                if (rm.Success)
                {
                    string atLocal = rm.Groups[1].Value;
                    if (!int.TryParse(rm.Groups[2].Value, out int requestId) || requestId <= 0) continue;
                    string engine = rm.Groups[3].Value;
                    int calls = int.Parse(rm.Groups[4].Value);
                    int failed = int.Parse(rm.Groups[5].Value);
                    int cached = int.Parse(rm.Groups[6].Value);
                    int skipped = int.Parse(rm.Groups[7].Value);
                    int elapsedMs = int.Parse(rm.Groups[8].Value);
                    string kind = rm.Groups[9].Value;

                    if (calls > 200 || failed > calls || cached > 200 || skipped > 200 || elapsedMs > 7_200_000)
                        continue;

                    var entry = new { requestId, calls, failed, cached, skipped, elapsedMs, kind, atLocal };
                    lastEngineRoutes[engine] = entry;
                    if (failed > 0)
                        lastEngineFailures[engine] = entry;
                }
            }
        }

        elapsedSamples.Sort();
        int? avg = elapsedSamples.Count > 0 ? (int)Math.Round(elapsedSamples.Average()) : null;
        int? p95 = elapsedSamples.Count > 0 ? elapsedSamples[Math.Min(elapsedSamples.Count - 1, (elapsedSamples.Count * 95 + 99) / 100 - 1)] : null;
        int? max = elapsedSamples.Count > 0 ? elapsedSamples[^1] : null;
        var ttsCache = WindowsNativeTtsService.GetAudioCacheStats();

        return JsonSerializer.Serialize(new
        {
            scope = "retained-log-window",
            samples = elapsedSamples.Count,
            statusCounts,
            elapsedMs = new { average = avg, p95, maximum = max },
            cacheHits,
            fallbackRequests,
            resumedSegments,
            lastEngineRoutes,
            lastEngineFailures,
            ttsCache = new { fileCount = ttsCache.FileCount, totalBytes = ttsCache.TotalBytes }
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string ReadBoundedTail(string path, int maxBytes)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = fs.Length;
            if (len <= 0) return "";
            long start = Math.Max(0, len - maxBytes);
            fs.Seek(start, SeekOrigin.Begin);
            byte[] buf = new byte[len - start];
            int read = fs.Read(buf, 0, buf.Length);
            return read <= 0 ? "" : Encoding.UTF8.GetString(buf, 0, read);
        }
        catch { return ""; }
    }
    public static string CreateBundle(string repoRoot, string outputZipPath, bool probeRpc = true)
    {
        if (string.IsNullOrWhiteSpace(outputZipPath))
            throw new ArgumentException("missing_output_path", nameof(outputZipPath));

        string fullOut = Path.GetFullPath(outputZipPath);
        if (File.Exists(fullOut))
            throw new IOException("destination_exists");

        string? parent = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var report = AxionBoxDoctorService.Run(repoRoot, probeRpc);
        string doctorJson = AxionBoxDoctorService.ToJson(report);
        string statusJson = StatusBridgeService.GetFullDiagnosticsJson(repoRoot);
        string summaryJson = CollectDiagnosticsSummaryJson(repoRoot);

        int okCount = report.Checks.Count(c => string.Equals(c.Status, "ok", StringComparison.OrdinalIgnoreCase));
        int warnCount = report.Checks.Count(c => string.Equals(c.Status, "warn", StringComparison.OrdinalIgnoreCase));
        int failCount = report.Checks.Count(c => string.Equals(c.Status, "fail", StringComparison.OrdinalIgnoreCase));

        string metadataJson = JsonSerializer.Serialize(new
        {
            version = 1,
            product = "AxionBox",
            createdUtc = DateTimeOffset.UtcNow.ToString("O"),
            osVersion = Environment.OSVersion.VersionString,
            runtimeVersion = Environment.Version.ToString(),
            checkCounts = new { ok = okCount, warn = warnCount, fail = failCount }
        }, new JsonSerializerOptions { WriteIndented = true });

        string tmpPath = fullOut + $".tmp.{Environment.ProcessId}.{Guid.NewGuid():N}";
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteEntry(zip, "metadata.json", metadataJson);
                WriteEntry(zip, "doctor.json", doctorJson);
                WriteEntry(zip, "status.json", statusJson);
                WriteEntry(zip, "diagnostics-summary.json", summaryJson);
            }
            if (File.Exists(fullOut))
                throw new IOException("destination_exists");
            File.Move(tmpPath, fullOut);
            return fullOut;
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }
}
