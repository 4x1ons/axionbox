using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AxionBox.Core.SystemInfra;

namespace AxionBox.Core.Ops;

/// <summary>
/// Pure C# privacy-safe support bundle exporter producing a bounded, strictly allowlisted ZIP.
/// Never overwrites an existing destination and never includes raw logs, user text, or secrets.
/// </summary>
public static class SupportBundleService
{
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
