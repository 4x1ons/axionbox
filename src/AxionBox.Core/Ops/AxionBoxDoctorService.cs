using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AxionBox.Core.Config;
using AxionBox.Core.Rgb;
using AxionBox.Core.SystemInfra;

namespace AxionBox.Core.Ops;

public sealed record DoctorCheck(string Id, string Category, string Status, string Summary, string Detail);

public sealed record DoctorReport(
    int Version,
    string CollectedUtc,
    string RepoRoot,
    string Commit,
    int OkCount,
    int WarnCount,
    int FailCount,
    DoctorCheck[] Checks);

/// <summary>
/// Unified privacy-safe health diagnostics shared by `axionbox-cli doctor`,
/// Named Pipe RPC (`doctor`), and WinUI `DiagnosticSettingsForm`.
/// Never exports secret values, TOML contents, or private user text.
/// </summary>
public static partial class AxionBoxDoctorService
{
    private const string PowerPolicyCertSubject = "CN=AxionBox Local PowerPolicy Maintainer";

    private static readonly string[] RequiredBinaries =
    [
        @"out\axionbox-cli.exe",
        @"out\axionbox-bg.exe",
        @"out\CursorSizeHost.exe",
        @"out\power-policy\PowerPolicyHost.exe",
        @"tools\ime-hud-winui\out\ImeHudWinUi.exe",
    ];

    private static readonly string[] ConfigFiles =
    [
        @"tools\translate\config.toml",
        @"tools\tts\config.toml",
        @"tools\raycast-scripts\ocr\config.toml",
        @"tools\power-policy\config.toml",
        @"tools\theme-scheduler\config.toml",
        @"tools\rgb\config.toml",
        @"tools\rdp\profiles.toml",
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static DoctorReport Run(
        string repoRoot,
        bool probeRpc = true,
        string? programFilesOverride = null,
        string? vaultPathOverride = null)
    {
        string root = RepoLocator.CanonicalizePath(repoRoot);
        bool checkHost = string.IsNullOrWhiteSpace(programFilesOverride);
        var checks = new List<DoctorCheck>
        {
            CheckBinaries(root),
            CheckWinUiStamp(root),
            CheckBrandAndNotifications(root, checkHostRegistry: checkHost),
            CheckResidents(root, checkHostTasks: checkHost),
            CheckRpc(root, probeRpc),
            CheckPowerPolicySync(root, programFilesOverride),
            CheckPythonRuntimes(root),
            CheckConfigs(root),
            CheckCredentials(vaultPathOverride)
        };

        int okCount = checks.Count(c => c.Status == "ok");
        int warnCount = checks.Count(c => c.Status == "warn");
        int failCount = checks.Count(c => c.Status == "fail");
        string commit = StatusBridgeService.ReadGitCommit(root);

        return new DoctorReport(
            Version: 1,
            CollectedUtc: DateTimeOffset.UtcNow.ToString("O"),
            RepoRoot: root,
            Commit: commit,
            OkCount: okCount,
            WarnCount: warnCount,
            FailCount: failCount,
            Checks: [.. checks]);
    }

    public static string ToJson(DoctorReport report) =>
        JsonSerializer.Serialize(report, JsonOptions);

    public static string FormatText(DoctorReport report)
    {
        var sb = new StringBuilder();
        string commitLabel = report.Commit.Length >= 8 ? report.Commit[..8] : "unknown";
        sb.AppendLine($"AxionBox Doctor (commit: {commitLabel})");
        foreach (var check in report.Checks)
        {
            string tag = check.Status.ToUpperInvariant() switch
            {
                "OK" => "OK  ",
                "WARN" => "WARN",
                "FAIL" => "FAIL",
                _ => "INFO"
            };
            sb.Append($"[{tag}] {check.Category}/{check.Id}: {check.Summary}");
            if (!string.IsNullOrEmpty(check.Detail))
                sb.Append($" ({check.Detail})");
            sb.AppendLine();
        }
        sb.AppendLine($"Summary: {report.OkCount} ok, {report.WarnCount} warn, {report.FailCount} fail");
        return sb.ToString().TrimEnd();
    }

    private static DoctorCheck CheckBinaries(string root)
    {
        var missing = new List<string>();
        foreach (string rel in RequiredBinaries)
        {
            if (!File.Exists(Path.Combine(root, rel)))
                missing.Add(rel.Replace('\\', '/'));
        }
        if (missing.Count == 0)
            return new DoctorCheck("binaries", "build", "ok", $"All {RequiredBinaries.Length} native binaries present", "");
        return new DoctorCheck("binaries", "build", "fail", $"{missing.Count} missing binary(ies)", string.Join(", ", missing));
    }

    private static DoctorCheck CheckWinUiStamp(string root)
    {
        string outStampPath = Path.Combine(root, "tools", "ime-hud-winui", "out", ".source-stamp");
        string testStampPath = Path.Combine(root, "tools", "ime-hud-winui", "test-out", ".source-stamp");
        string outStamp = ReadStampFile(outStampPath);
        string testStamp = ReadStampFile(testStampPath);

        if (string.IsNullOrEmpty(outStamp))
            return new DoctorCheck("winui-stamp", "build", "warn", "No deployed WinUI source stamp", "run Deploy-AxionBox.ps1");

        string shortOut = outStamp.Length >= 12 ? outStamp[..12] : outStamp;
        if (!string.IsNullOrEmpty(testStamp) && !string.Equals(outStamp, testStamp, StringComparison.OrdinalIgnoreCase))
        {
            string shortTest = testStamp.Length >= 12 ? testStamp[..12] : testStamp;
            return new DoctorCheck("winui-stamp", "build", "warn", "WinUI test-out differs from deployed out", $"out={shortOut}, test-out={shortTest}");
        }

        return new DoctorCheck("winui-stamp", "build", "ok", "WinUI build stamp matches", shortOut);
    }

    private static DoctorCheck CheckResidents(string root, bool checkHostTasks = true)
    {
        var wd = new WatchdogService(root);
        bool ahk = wd.IsAhkRunning();
        bool lease = wd.IsDeployLeaseHeld();
        var pp = wd.CheckPowerPolicyHeartbeat();
        string hud = StatusBridgeService.CheckHudState(root, 0, limited: false);

        bool allOk = ahk && hud == "running" && pp.State == "running" && !lease;
        string summary = $"ahk={(ahk ? "running" : "stopped")}, hud={hud}, power={pp.State}";
        if (checkHostTasks
            && ControlsStore.IsModuleEnabled(root, "rgb", defaultWhenMissing: true)
            && QueryScheduledTaskExists(@"\AxionBox-RgbAmbient"))
        {
            bool rgbRunning = RgbAmbientService.IsWriterMutexHeld();
            bool lightsOff = File.Exists(RgbAmbientService.GetLightsDisabledFlagPath());
            summary += $", rgb={(rgbRunning ? (lightsOff ? "paused-off" : "running") : "stopped")}";
            allOk = allOk && rgbRunning;
        }

        string status = allOk ? "ok" : "warn";
        string detail = lease ? "deploy_lease_held" : (pp.Pid.HasValue ? $"powerPid={pp.Pid.Value}" : pp.Detail);
        return new DoctorCheck("residents", "runtime", status, summary, detail);
    }

    private static DoctorCheck CheckRpc(string root, bool probeRpc)
    {
        if (!probeRpc)
            return new DoctorCheck("rpc", "runtime", "ok", "Inside RPC host", $"pid={Environment.ProcessId}");

        var (connected, resp) = ToolboxRpcClient.TryCall(root, "ping", timeoutMs: 250);
        if (connected && !string.IsNullOrWhiteSpace(resp))
        {
            try
            {
                using var doc = JsonDocument.Parse(resp);
                if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                {
                    int pid = doc.RootElement.TryGetProperty("pid", out var pidEl) && pidEl.TryGetInt32(out int p) ? p : 0;
                    return new DoctorCheck("rpc", "runtime", "ok", "Named Pipe RPC reachable", pid > 0 ? $"hudPid={pid}" : "");
                }
            }
            catch { }
        }
        return new DoctorCheck("rpc", "runtime", "warn", "Named Pipe RPC unreachable", "CLI falls back to direct execution");
    }
}
