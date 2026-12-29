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
    private static int HandleCredentials(string repo, string[] args)
    {
        if (args.Length == 0) return 2;
        string action = args[0].ToLowerInvariant();
        string? vaultOverride = GetOption(args, "--vault");
        if (action == "list")
        {
            var keys = CredentialStore.LoadAll(vaultOverride).Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", keys }));
            return 0;
        }
        if (action == "set" && args.Length >= 2)
        {
            string key = args[1];
            string value = Console.In.ReadToEnd().Trim();
            CredentialStore.SetSecret(key, value, vaultOverride);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", key }));
            return 0;
        }
        if (action == "clear" && args.Length >= 2)
        {
            CredentialStore.SetSecret(args[1], "", vaultOverride);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", key = args[1] }));
            return 0;
        }
        if (action == "migrate")
        {
            bool clearPlaintext = args.Contains("--clear-plaintext", StringComparer.OrdinalIgnoreCase);
            string cfgPath = Path.Combine(repo, "tools", "translate", "config.toml");
            if (!File.Exists(cfgPath))
            {
                Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", migrated = Array.Empty<string>(), clearedPlaintext = false }));
                return 0;
            }
            string[] candidateKeys =
            [
                "tencent.secret_id",
                "tencent.secret_key",
                "aliyun.access_key_id",
                "aliyun.access_key_secret",
                "openai.api_key"
            ];
            var doc = TomlDocumentStore.LoadFile(cfgPath);
            var existing = CredentialStore.LoadAll(vaultOverride);
            var migrated = new List<string>();
            var clears = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string key in candidateKeys)
            {
                string val = doc.GetString(key, "").Trim();
                if (string.IsNullOrEmpty(val)) continue;
                existing[key] = val;
                migrated.Add(key);
                clears[key] = "";
            }
            bool cleared = false;
            if (migrated.Count > 0)
            {
                CredentialStore.SaveAll(existing, vaultOverride);
                if (clearPlaintext)
                {
                    byte[] updated = TomlDocumentStore.RenderUpdates(doc.RawBytes, clears);
                    AtomicFile.WriteBytesAtomic(cfgPath, updated);
                    cleared = true;
                }
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "ok",
                migrated,
                clearedPlaintext = cleared,
                vaultPath = vaultOverride ?? CredentialStore.GetVaultPath()
            }));
            return 0;
        }
        return 2;
    }

    private static int HandleScene(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string action = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "list";
        if (action == "list")
        {
            if (!noRpc)
            {
                var (ok, json) = ToolboxRpcClient.TryCall(repo, "scene-list", timeoutMs: 150);
                if (ok && !string.IsNullOrWhiteSpace(json)) { Console.WriteLine(json); return 0; }
            }
            Console.WriteLine(SceneProfileService.GetSnapshotJson(repo));
            return 0;
        }
        if (action == "apply" && args.Length >= 2)
        {
            string target = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ElementAtOrDefault(1) ?? args[1];
            if (!noRpc)
            {
                var (ok, json) = ToolboxRpcClient.TryCall(repo, "scene-apply", target, timeoutMs: 150);
                if (ok && !string.IsNullOrWhiteSpace(json)) { Console.WriteLine(json); return 0; }
            }
            Console.WriteLine(SceneProfileService.ApplySceneJson(repo, target));
            return 0;
        }
        if (action == "restore")
        {
            if (!noRpc)
            {
                var (ok, json) = ToolboxRpcClient.TryCall(repo, "scene-restore", timeoutMs: 150);
                if (ok && !string.IsNullOrWhiteSpace(json)) { Console.WriteLine(json); return 0; }
            }
            Console.WriteLine(SceneProfileService.RestoreJson(repo));
            return 0;
        }
        return 2;
    }

    private static int HandleRdp(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string action = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "list";
        if (action == "list")
        {
            if (!noRpc)
            {
                var (connected, rpcJson) = ToolboxRpcClient.TryCall(repo, "rdp-list", timeoutMs: 150);
                if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(rpcJson);
                        if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                        {
                            Console.WriteLine(JsonSerializer.Serialize(new
                            {
                                status = "ok",
                                default_profile = doc.RootElement.GetProperty("default_profile"),
                                profiles = doc.RootElement.GetProperty("profiles")
                            }));
                            return 0;
                        }
                    }
                    catch { }
                }
            }
            var (def, profiles) = RdpProfileService.LoadProfiles(repo);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", default_profile = def, profiles }));
            return 0;
        }
        if (action == "resolve")
        {
            string? target = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ElementAtOrDefault(1);
            if (!noRpc)
            {
                var (connected, rpcJson) = ToolboxRpcClient.TryCallPayload(
                    repo,
                    new { cmd = "rdp-resolve", target },
                    connectTimeoutMs: 150,
                    readTimeoutMs: 1500);
                if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(rpcJson);
                        if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                        {
                            Console.WriteLine(rpcJson);
                            return 0;
                        }
                    }
                    catch { }
                }
            }
            var (profile, resolvedPath) = RdpProfileService.ResolveProfile(repo, target);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                status = "ok",
                name = profile.Name,
                rdp_file = profile.RdpFile,
                full_path = resolvedPath,
                title_match = profile.TitleMatch,
                fullscreen = profile.Fullscreen,
                clipboard_consent_timeout_ms = profile.ClipboardConsentTimeoutMs,
                is_default = profile.IsDefault
            }));
            return 0;
        }
        if (action == "connect")
        {
            string? target = args.Length >= 2 ? args[1] : null;
            bool ok = RdpProfileService.LaunchProfile(repo, target, out string detail);
            Console.WriteLine(JsonSerializer.Serialize(new { status = ok ? "ok" : "error", detail }));
            return ok ? 0 : 1;
        }
        if (action == "add")
        {
            string? name = GetOption(args, "--name");
            string? file = GetOption(args, "--file");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(file))
                return 2;
            string? title = GetOption(args, "--title");
            bool fullscreen = !string.Equals(GetOption(args, "--fullscreen"), "false", StringComparison.OrdinalIgnoreCase);
            bool setDefault = args.Contains("--default", StringComparer.OrdinalIgnoreCase);
            RdpProfileService.SaveProfile(repo, name, file, title, fullscreen, 2000, setDefault);
            Console.WriteLine(JsonSerializer.Serialize(new { status = "ok", name = name.Trim().ToLowerInvariant() }));
            return 0;
        }
        if (action == "remove" && args.Length >= 2)
        {
            bool removed = RdpProfileService.DeleteProfile(repo, args[1]);
            Console.WriteLine(JsonSerializer.Serialize(new { status = removed ? "ok" : "not_found", name = args[1] }));
            return removed ? 0 : 1;
        }
        return 2;
    }

    private static int HandleRgb(string repo, string[] args)
    {
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string action = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))?.ToLowerInvariant() ?? "status";
        var svc = new RgbAmbientService(repo);
        switch (action)
        {
            case "status":
            {
                if (!noRpc)
                {
                    var (connected, rpcJson) = ToolboxRpcClient.TryCall(repo, "rgb-status", timeoutMs: 150);
                    if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                    {
                        Console.WriteLine(rpcJson);
                        return 0;
                    }
                }
                Console.WriteLine(svc.GetStatusJson());
                return 0;
            }
            case "toggle":
            {
                if (!noRpc)
                {
                    var (connected, rpcJson) = ToolboxRpcClient.TryCall(repo, "rgb-toggle", timeoutMs: 150);
                    if (connected && !string.IsNullOrWhiteSpace(rpcJson))
                    {
                        Console.WriteLine(rpcJson);
                        return 0;
                    }
                }
                var (lightsEnabled, flagPath) = RgbAmbientService.ToggleLights(repo);
                Console.WriteLine(JsonSerializer.Serialize(new { ok = true, lightsEnabled, flagPath }));
                return 0;
            }
            case "devices":
                Console.WriteLine(svc.ListDevicesJson());
                return 0;
            case "inspect":
            {
                bool liveOnly = args.Contains("--live", StringComparer.OrdinalIgnoreCase);
                string? backend = GetOption(args, "--backend");
                Console.WriteLine(svc.InspectJson(liveOnly: liveOnly, backendOverride: backend));
                return 0;
            }
            case "bench":
            {
                int frames = int.TryParse(GetOption(args, "--frames"), out int f) ? f : 20;
                var result = RgbAmbientService.RunBench(frames);
                Console.WriteLine(JsonSerializer.Serialize(result));
                return 0;
            }
            case "dry-run":
            {
                double secs = double.TryParse(GetOption(args, "--seconds"), System.Globalization.CultureInfo.InvariantCulture, out double s) ? s : 3.0;
                string? backend = GetOption(args, "--backend");
                return svc.RunDryRun(secs, backend);
            }
            case "lights-off":
                return svc.RunLightsOff();
            case "ambient":
            {
                double secs = double.TryParse(GetOption(args, "--seconds"), System.Globalization.CultureInfo.InvariantCulture, out double s) ? s : 0.0;
                string? backend = GetOption(args, "--backend");
                return svc.RunAmbient(secs, backendOverride: backend);
            }
            default:
                return UnknownCommand("rgb " + action);
        }
    }

    private static int HandleDoctor(string repo, string[] args)
    {
        bool asJson = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        var report = AxionBoxDoctorService.Run(repo, probeRpc: !noRpc);
        Console.WriteLine(asJson ? AxionBoxDoctorService.ToJson(report) : AxionBoxDoctorService.FormatText(report));
        return report.FailCount == 0 ? 0 : 1;
    }

    private static int HandleRpcPing(string repo)
    {
        var (connected, resp) = ToolboxRpcClient.TryCall(repo, "ping", timeoutMs: 500);
        if (!connected || string.IsNullOrWhiteSpace(resp))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { status = "unreachable" }));
            return 1;
        }
        Console.WriteLine(resp);
        return 0;
    }

    private static int HandleStatus(string repo)
    {
        bool noRpc = Environment.GetCommandLineArgs().Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        if (!noRpc)
        {
            var (connected, rpcJson) = ToolboxRpcClient.TryCall(repo, "status", timeoutMs: 150);
            if (connected && !string.IsNullOrWhiteSpace(rpcJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(rpcJson);
                    if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            repo,
                            ahk = doc.RootElement.GetProperty("ahk").GetString(),
                            deployLease = doc.RootElement.GetProperty("deployLease").GetBoolean(),
                            powerPolicy = doc.RootElement.GetProperty("powerPolicy"),
                            viaRpc = true
                        }));
                        return 0;
                    }
                }
                catch { }
            }
        }

        var wd = new WatchdogService(repo);
        var pp = wd.CheckPowerPolicyHeartbeat();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            repo,
            ahk = wd.IsAhkRunning() ? "running" : "not-running",
            deployLease = wd.IsDeployLeaseHeld(),
            powerPolicy = pp
        }));
        return 0;
    }

    private static int HandleSupportBundle(string repo, string[] args)
    {
        string? outPath = GetOption(args, "--out") ?? (args.Length > 0 && !args[0].StartsWith("--") ? args[0] : null);
        if (string.IsNullOrWhiteSpace(outPath))
        {
            Console.Error.WriteLine("ERROR|missing_out|Use --out <zip-path>");
            return 2;
        }
        bool noRpc = args.Contains("--no-rpc", StringComparer.OrdinalIgnoreCase);
        string created = SupportBundleService.CreateBundle(repo, outPath, probeRpc: !noRpc);
        Console.WriteLine(JsonSerializer.Serialize(new { ok = true, path = created }));
        return 0;
    }

}
