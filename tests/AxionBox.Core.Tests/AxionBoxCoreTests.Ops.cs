using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AxionBox.Core.Audio;
using AxionBox.Core.Capture;
using AxionBox.Core.Config;
using AxionBox.Core.Ops;
using AxionBox.Core.Rgb;
using AxionBox.Core.SystemInfra;
using AxionBox.Core.Theme;
using AxionBox.Core.Translate;
using AxionBox.CursorSizeHost;
using Xunit;

namespace AxionBox.Core.Tests;

public sealed partial class AxionBoxCoreTests
{
    [Fact]
    public void WatchdogService_HeartbeatFreshnessAndPidReuseDetection()
    {
        string fakeRepo = Path.Combine(_tempRoot, "repo-wd");
        Directory.CreateDirectory(fakeRepo);
        var wd = new WatchdogService(fakeRepo);
        string hb = Path.Combine(_tempRoot, "pp-status.json");

        long myFt = ProcessIdentity.GetCurrentProcessCreationFileTime();
        AtomicFile.WriteTextAtomic(hb, JsonSerializer.Serialize(new
        {
            version = 2,
            pid = Environment.ProcessId,
            creationFileTimeUtc = myFt,
            updatedUtc = DateTimeOffset.UtcNow.ToString("O")
        }));
        Assert.Equal("running", wd.CheckPowerPolicyHeartbeat(hb).State);

        AtomicFile.WriteTextAtomic(hb, JsonSerializer.Serialize(new
        {
            version = 2,
            pid = Environment.ProcessId,
            creationFileTimeUtc = myFt + 12345,
            updatedUtc = DateTimeOffset.UtcNow.ToString("O")
        }));
        Assert.Equal("pid_reused", wd.CheckPowerPolicyHeartbeat(hb).Detail);
    }

    [Fact]
    public void WatchdogService_MutexNamesMatchAhkFnv1aContract_AndDetectActiveMutexes()
    {
        const string sampleRepo = @"C:\Users\Example\Projects\axionbox";
        string expectedHash = RepoLocator.ComputeFnv1a32(sampleRepo).ToString("x8");
        string actualHash = RepoLocator.ComputeInstanceHashHex(sampleRepo + "\\");
        Assert.Equal(8, actualHash.Length);
        Assert.Equal(expectedHash, actualHash);

        string fakeRepo = Path.Combine(_tempRoot, "wd-mutex-repo-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(fakeRepo);
        var wd = new WatchdogService(fakeRepo);
        Assert.StartsWith(@"Local\AxionBox-Instance-", wd.AhkInstanceMutexName);
        Assert.EndsWith("-Deployment", wd.DeployLeaseMutexName);
        Assert.False(wd.IsAhkRunning());
        Assert.False(wd.IsDeployLeaseHeld());

        using (var ahkMutex = new Mutex(false, wd.AhkInstanceMutexName))
        {
            Assert.True(wd.IsAhkRunning());
            GC.KeepAlive(ahkMutex);
        }
        Assert.False(wd.IsAhkRunning());

        // Hold deploy lease on a dedicated background thread so WaitOne(0) on test thread sees it locked.
        using var heldEvent = new ManualResetEventSlim(false);
        using var releaseEvent = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            using var deployMutex = new Mutex(true, wd.DeployLeaseMutexName, out bool created);
            if (created)
            {
                heldEvent.Set();
                releaseEvent.Wait(TimeSpan.FromSeconds(5));
                deployMutex.ReleaseMutex();
            }
            else
            {
                heldEvent.Set();
            }
        });
        holder.Start();
        try
        {
            Assert.True(heldEvent.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(wd.IsDeployLeaseHeld());
        }
        finally
        {
            releaseEvent.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
        Assert.False(wd.IsDeployLeaseHeld());
    }

    [Fact]
    public void MaintenanceCenterService_SnapshotNormalizationAndCancelGating()
    {
        string repo = Path.Combine(_tempRoot, "maint-repo");
        string stateDir = Path.Combine(repo, ".axionbox-state");
        Directory.CreateDirectory(stateDir);
        var idle = MaintenanceCenterService.GetState(repo);
        Assert.Equal("idle", idle.Stage);
        Assert.False(idle.Cancellable);

        var ex = Assert.Throws<InvalidOperationException>(() => MaintenanceCenterService.RequestCancelJson(repo));
        Assert.Equal("stage_not_cancellable", ex.Message);

        File.WriteAllText(Path.Combine(stateDir, "maintenance-progress.json"),
            "{\"Version\":1,\"Stage\":\"build\",\"Result\":\"running\",\"UpdatedUtc\":\"2026-12-18T00:00:00Z\",\"Failure\":\"build_failed\"}");
        var running = MaintenanceCenterService.GetState(repo);
        Assert.Equal("build", running.Stage);
        Assert.True(running.Cancellable);
        Assert.Equal("build_failed", running.Failure);

        string cancelJson = MaintenanceCenterService.RequestCancelJson(repo);
        Assert.Contains("\"cancelled_stage\":\"build\"", cancelJson);
        Assert.True(File.Exists(Path.Combine(stateDir, "maintenance-cancel.flag")));
    }

    [Fact]
    public void CaptureActivityService_ReceiptSnapshotAndRecordingState()
    {
        string repo = Path.Combine(_tempRoot, "cap-repo");
        string stateDir = Path.Combine(repo, ".axionbox-state");
        Directory.CreateDirectory(stateDir);
        string img = Path.Combine(repo, "shot.png");
        File.WriteAllBytes(img, [0x89, 0x50, 0x4E, 0x47]);
        var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
        string tok = "0123456789abcdef0123456789abcdef";
        File.WriteAllText(Path.Combine(stateDir, "capture-screenshot.json"),
            $"{{\"version\":1,\"id\":\"{tok}\",\"mode\":\"Screenshot\",\"deadlineUtc\":\"2026-12-18T10:05:00Z\"}}");
        File.WriteAllText(Path.Combine(stateDir, "capture-result-screenshot.json"),
            JsonSerializer.Serialize(new
            {
                version = 1, id = tok, mode = "Screenshot", state = "completed", reason = "none",
                clipboard = "success", extra_copy = "off", updated_utc = "2026-12-18T09:59:55Z", file_path = img
            }));
        string snap = CaptureActivityService.GetSnapshotJson(repo, now);
        Assert.Contains("\"state\":\"completed\"", snap);
        Assert.Contains("\"has_file\":true", snap);
        Assert.DoesNotContain("shot.png", snap);
        Assert.Equal("idle", CaptureActivityService.GetRecordingState(repo, now));
    }

    [Fact]
    public void CredentialsBridgeService_SavesToDpapiClearsTomlAndValidatesPairs()
    {
        string repo = Path.Combine(_tempRoot, "cred-repo");
        string cfgDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(cfgDir);
        string cfgPath = Path.Combine(cfgDir, "config.toml");
        string vault = Path.Combine(repo, "vault.dpapi");
        File.WriteAllText(cfgPath, "# keep\n[tencent]\nsecret_id = \"\"\nsecret_key = \"\"\nprefer_config_credentials = false\n");

        using var snapDoc = JsonDocument.Parse(CredentialsBridgeService.GetSnapshotJson(repo, vault));
        string rev = snapDoc.RootElement.GetProperty("revision").GetString()!;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            CredentialsBridgeService.ApplyRequestJson(repo, new { provider = "tencent", revision = rev, changes = new { secret_id = "ONLY_ID" } }, vault));
        Assert.Equal("invalid_credentials_pair", ex.Message);

        using var savedDoc = JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo,
            new { provider = "tencent", revision = rev, changes = new { secret_id = "ID_1", secret_key = "KEY_2" } }, vault));
        var fields = savedDoc.RootElement.GetProperty("providers")[0].GetProperty("fields");
        Assert.Equal("dpapi", fields[0].GetProperty("source").GetString());
        string afterToml = File.ReadAllText(cfgPath);
        Assert.DoesNotContain("ID_1", afterToml);
        Assert.DoesNotContain("KEY_2", afterToml);
        Assert.Contains("# keep", afterToml);

        string rev2 = savedDoc.RootElement.GetProperty("revision").GetString()!;
        using var clearedDoc = JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo,
            new { provider = "tencent", revision = rev2, clear = true }, vault));
        Assert.Empty(CredentialStore.LoadAll(vault));
    }

    [Fact]
    public void ReloadCoordinatorService_SubmitsBlocksBusyAndReconcilesCompleted()
    {
        string repo = Path.Combine(_tempRoot, "reload-repo");
        string stateDir = Path.Combine(repo, ".axionbox-state");
        string themeDir = Path.Combine(repo, "tools", "theme-scheduler");
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(themeDir);
        byte[] cfgBytes = Encoding.UTF8.GetBytes("[schedule]\n");
        File.WriteAllBytes(Path.Combine(themeDir, "config.toml"), cfgBytes);
        string cfgRev = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cfgBytes)).ToLowerInvariant();
        File.WriteAllText(Path.Combine(stateDir, "reload-pending.json"), $"{{\"theme\":\"{cfgRev}\"}}");

        using var reqDoc = JsonDocument.Parse(ReloadCoordinatorService.ApplyRequestJson(repo, new { action = "reload" }));
        string reqId = reqDoc.RootElement.GetProperty("id").GetString()!;
        Assert.Equal(32, reqId.Length);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ReloadCoordinatorService.ApplyRequestJson(repo, new { action = "reload" }));
        Assert.Equal("reload_busy", ex.Message);

        File.WriteAllText(Path.Combine(stateDir, "reload-result.json"),
            $"{{\"id\":\"{reqId}\",\"status\":\"completed\",\"completed\":\"theme\",\"failed\":\"\"}}");
        using var snapAfter = JsonDocument.Parse(ReloadCoordinatorService.GetSnapshotJson(repo));
        Assert.Equal(0, snapAfter.RootElement.GetProperty("pending").GetArrayLength());
    }

    [Fact]
    public void PreferencesBridgeService_SaveSparseSectionResetAndRevisionConflict()
    {
        string repo = Path.Combine(_tempRoot, "prefs-repo");
        Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "tts"));
        File.WriteAllText(Path.Combine(repo, "tools", "translate", "config.toml"), "engine = \"tencent\"\ntarget_language = \"auto\"\n");
        File.WriteAllText(Path.Combine(repo, "tools", "tts", "config.toml"), "engine = \"auto\"\nrate = \"+0%\"\n");

        using var snap = JsonDocument.Parse(PreferencesBridgeService.GetSnapshotJson(repo));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;
        string baseRev = snap.RootElement.GetProperty("base_revision").GetString()!;

        using var saved = JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
        {
            revision = rev,
            changes = new { translate = new { target_language = "en" }, tts = new { rate = "+5%" } }
        }));
        Assert.Equal("en", saved.RootElement.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString());
        string rev2 = saved.RootElement.GetProperty("revision").GetString()!;

        using var reset = JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
        {
            revision = rev2,
            changes = new { },
            reset_section = "translate",
            base_revision = baseRev
        }));
        Assert.Equal("auto", reset.RootElement.GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString());
        Assert.Equal("+5%", reset.RootElement.GetProperty("values").GetProperty("tts").GetProperty("rate").GetString());
    }

    [Fact]
    public void ControlsBridgeService_ParsesShortcutsDetectsConflictsAndSavesAtomically()
    {
        string repo = Path.Combine(_tempRoot, "ctrl-repo");
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

        using var snap = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;
        Assert.True(snap.RootElement.GetProperty("values").GetProperty("module_theme_enabled").GetBoolean());

        using var saved = JsonDocument.Parse(ControlsBridgeService.ApplyRequestJson(repo, new
        {
            revision = rev,
            changes = new { module_theme_enabled = false }
        }));
        Assert.False(saved.RootElement.GetProperty("values").GetProperty("module_theme_enabled").GetBoolean());

        string rev2 = saved.RootElement.GetProperty("revision").GetString()!;
        var ex = Assert.Throws<InvalidOperationException>(() =>
            ControlsBridgeService.ApplyRequestJson(repo, new
            {
                revision = rev2,
                changes = new { binding_TranslateSelectedText = "~CapsLock & s" }
            }));
        Assert.Equal("hotkey_conflict_SpeakSelectedText_TranslateSelectedText", ex.Message);
    }

    [Fact]
    public void ConfigurationBridgeService_ValidatesWritesTomlAndMarksReloadPending()
    {
        string repo = Path.Combine(_tempRoot, "cfg-repo");
        string themeDir = Path.Combine(repo, "tools", "theme-scheduler");
        Directory.CreateDirectory(themeDir);
        File.WriteAllText(Path.Combine(themeDir, "config.toml"), "# header\n[schedule]\nfixed_light_time = \"07:00\"\n");

        using var snap = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repo, "theme"));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ConfigurationBridgeService.ApplyRequestJson(repo, "theme", new
            {
                revision = rev,
                changes = new Dictionary<string, object> { ["schedule.fixed_light_time"] = "25:99" }
            }));
        Assert.Equal("invalid_schedule.fixed_light_time", ex.Message);

        using var saved = JsonDocument.Parse(ConfigurationBridgeService.ApplyRequestJson(repo, "theme", new
        {
            revision = rev,
            changes = new Dictionary<string, object> { ["schedule.fixed_light_time"] = "08:15" }
        }));
        Assert.Contains("08:15", File.ReadAllText(Path.Combine(themeDir, "config.toml")));
        using var reloadSnap = JsonDocument.Parse(ReloadCoordinatorService.GetSnapshotJson(repo));
        Assert.Equal(1, reloadSnap.RootElement.GetProperty("pending").GetArrayLength());
    }

    [Fact]
    public void SettingsSearchCatalogService_AndStatusBridgeServiceContracts()
    {
        using var cat = JsonDocument.Parse(SettingsSearchCatalogService.GetCatalogJson());
        Assert.Equal("ok", cat.RootElement.GetProperty("status").GetString());
        Assert.True(cat.RootElement.GetProperty("items").GetArrayLength() >= 100);

        string realRepo = RepoLocator.FindRepositoryRoot()!;
        using var st = JsonDocument.Parse(StatusBridgeService.GetStatusJson(realRepo, Environment.ProcessId));
        Assert.Equal("ok", st.RootElement.GetProperty("status").GetString());
        Assert.Equal(5, st.RootElement.GetProperty("components").GetArrayLength());
        Assert.Equal(40, st.RootElement.GetProperty("commit").GetString()!.Length);
    }

    [Fact]
    public void SceneProfileService_AppliesScenesPreservesCapsLockAndRestores()
    {
        string repo = Path.Combine(_tempRoot, "scene-repo");
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

        using var before = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
        Assert.True(before.RootElement.GetProperty("values").GetProperty("feature_FindMouse_enabled").GetBoolean());

        using var gaming = JsonDocument.Parse(SceneProfileService.ApplySceneJson(repo, "gaming"));
        Assert.Equal("gaming", gaming.RootElement.GetProperty("active").GetString());
        Assert.True(gaming.RootElement.GetProperty("can_restore").GetBoolean());

        using var afterGaming = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
        var gv = afterGaming.RootElement.GetProperty("values");
        Assert.False(gv.GetProperty("feature_FindMouse_enabled").GetBoolean());
        Assert.True(gv.GetProperty("feature_CapsLockIme_enabled").GetBoolean());
        Assert.True(gv.GetProperty("feature_AudioSwitcher_enabled").GetBoolean());

        SceneProfileService.ApplySceneJson(repo, "presentation");
        using var restored = JsonDocument.Parse(SceneProfileService.RestoreJson(repo));
        Assert.Equal("", restored.RootElement.GetProperty("active").GetString());
        Assert.False(restored.RootElement.GetProperty("can_restore").GetBoolean());

        using var afterRestore = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(repo));
        Assert.True(afterRestore.RootElement.GetProperty("values").GetProperty("feature_FindMouse_enabled").GetBoolean());
    }

    [Fact]
    public void CredentialsBridgeService_OpenAiDpapiRoundtrip()
    {
        string repo = Path.Combine(_tempRoot, "openai-cred-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        File.WriteAllText(Path.Combine(transDir, "config.toml"), "[openai]\nbase_url = \"\"\nmodel = \"translategemma\"\n");
        string vault = Path.Combine(_tempRoot, "openai.dpapi");

        using var snap = JsonDocument.Parse(CredentialsBridgeService.GetSnapshotJson(repo, vault));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;
        var providers = snap.RootElement.GetProperty("providers").EnumerateArray().ToArray();
        Assert.Contains(providers, p => p.GetProperty("id").GetString() == "openai");

        using var saved = JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo, new
        {
            provider = "openai",
            revision = rev,
            changes = new { api_key = "sk-test-12345" }
        }, vault));
        var openaiAfterSave = saved.RootElement.GetProperty("providers").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "openai");
        Assert.Equal("dpapi", openaiAfterSave.GetProperty("fields")[0].GetProperty("source").GetString());
        Assert.DoesNotContain("sk-test-12345", File.ReadAllText(Path.Combine(transDir, "config.toml")));

        string rev2 = saved.RootElement.GetProperty("revision").GetString()!;
        using var cleared = JsonDocument.Parse(CredentialsBridgeService.ApplyRequestJson(repo, new
        {
            provider = "openai",
            revision = rev2,
            clear = true
        }, vault));
        Assert.DoesNotContain("openai.api_key", CredentialStore.LoadAll(vault).Keys);
    }

    [Fact]
    public void WatchdogService_FindAutoHotkeyV2ReturnsNullOrExistingExecutable()
    {
        string repo = RepoLocator.FindRepositoryRoot()!;
        var wd = new WatchdogService(repo);
        string? found = wd.FindAutoHotkeyV2();
        Assert.True(found == null || File.Exists(found));
    }

    [Fact]
    public void SceneProfileService_IncrementalRestorePreservesUnrelatedUserEdits()
    {
        string fakeRepo = Path.Combine(_tempRoot, "scene-inc-repo");
        Directory.CreateDirectory(Path.Combine(fakeRepo, "ahk"));
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(fakeRepo, "ahk", "shortcuts.ahk"));
        string ctrlPath = ControlsStore.GetControlsPath(fakeRepo);
        AtomicFile.WriteTextAtomic(ctrlPath, "{\"version\":1,\"module_rgb_enabled\":true,\"feature_ToggleHiddenFiles_enabled\":true}");

        SceneProfileService.ApplySceneJson(fakeRepo, "presentation");

        using (var snap = JsonDocument.Parse(ControlsBridgeService.GetSnapshotJson(fakeRepo)))
        {
            string rev = snap.RootElement.GetProperty("revision").GetString()!;
            ControlsBridgeService.ApplyRequestJson(fakeRepo, new
            {
                revision = rev,
                changes = new Dictionary<string, object> { ["feature_ToggleHiddenFiles_enabled"] = false }
            });
        }

        SceneProfileService.RestoreJson(fakeRepo);
        using var after = JsonDocument.Parse(AtomicFile.ReadTextBounded(ctrlPath));
        Assert.True(after.RootElement.GetProperty("module_rgb_enabled").GetBoolean());
        Assert.False(after.RootElement.GetProperty("feature_ToggleHiddenFiles_enabled").GetBoolean());
    }

    [Fact]
    public void RdpProfileService_SaveListDefaultDeleteAndTraversalRejection()
    {
        string repo = Path.Combine(_tempRoot, "rdp-repo");
        Directory.CreateDirectory(RdpProfileService.GetRdpDirectory(repo));
        File.WriteAllText(Path.Combine(RdpProfileService.GetRdpDirectory(repo), "office.rdp"), "full address:s:127.0.0.1\n");

        RdpProfileService.SaveProfile(repo, "office", "office.rdp", "Office PC", fullscreen: true, setAsDefault: true);
        RdpProfileService.SaveProfile(repo, "lab", "lab.rdp", "Lab Box", fullscreen: false, setAsDefault: false);

        var (def, list) = RdpProfileService.LoadProfiles(repo);
        Assert.Equal("office", def);
        Assert.Equal(2, list.Count);
        var (resolved, resolvedPath) = RdpProfileService.ResolveProfile(repo, null);
        Assert.Equal("office", resolved.Name);
        Assert.EndsWith("office.rdp", resolvedPath, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<ArgumentException>(() => RdpProfileService.SaveProfile(repo, "../evil", "evil.rdp"));
        Assert.Throws<InvalidOperationException>(() => RdpProfileService.SaveProfile(repo, "escape", "..\\..\\secret.rdp"));

        Assert.True(RdpProfileService.DeleteProfile(repo, "office"));
        var (defAfter, listAfter) = RdpProfileService.LoadProfiles(repo);
        Assert.Equal("", defAfter);
        Assert.Single(listAfter);
        Assert.Equal("lab", listAfter[0].Name);
    }

    [Fact]
    public void SceneProfileService_AutoTriggerRespectsManualOverrideAndNormalizesRules()
    {
        string repo = Path.Combine(_tempRoot, "scene-auto-repo");
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

        SceneProfileService.SaveRules(repo, new SceneProfileService.SceneAutoRules(
            AutoSwitchEnabled: true,
            GamingProcesses: [" CS2.exe ", "cs2", "VALORANT"],
            PresentationProcesses: ["POWERPNT.EXE"],
            LinkAudioOnScene: false,
            LinkThemeOnScene: false));

        var rules = SceneProfileService.GetRules(repo);
        Assert.True(rules.AutoSwitchEnabled);
        Assert.Equal(2, rules.GamingProcesses.Length);
        Assert.Contains("cs2", rules.GamingProcesses);

        Assert.Equal(("apply", "gaming"), SceneProfileService.EvaluateAutoTrigger(repo, "cs2.exe"));

        SceneProfileService.ApplySceneJson(repo, "gaming", autoTriggered: true);
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "cs2").Action);
        Assert.Equal("restore", SceneProfileService.EvaluateAutoTrigger(repo, "explorer").Action);

        SceneProfileService.RestoreJson(repo);
        SceneProfileService.ApplySceneJson(repo, "presentation", autoTriggered: false);
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "cs2").Action);
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "explorer").Action);
    }

    [Fact]
    public void ToolboxRpc_NamedPipeRoundtrip()
    {
        string repo = Path.Combine(_tempRoot, "rpc-repo");
        Directory.CreateDirectory(repo);
        string pipeName = "AxionBox-RpcTest-" + Guid.NewGuid().ToString("N")[..12];
        using var server = new AxionBoxRpcServer(repo, pipeName);

        var (okPing, pingJson) = ToolboxRpcClient.TryCall(repo, "ping", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okPing && pingJson != null);
        Assert.Contains("\"ok\":true", pingJson);

        var (okScene, sceneJson) = ToolboxRpcClient.TryCall(repo, "scene-list", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okScene && sceneJson != null);
        Assert.Contains("\"gaming\"", sceneJson);

        var (okRdp, rdpJson) = ToolboxRpcClient.TryCall(repo, "rdp-list", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okRdp && rdpJson != null);
        Assert.Contains("\"ok\":true", rdpJson);

        var (okBad, badJson) = ToolboxRpcClient.TryCall(repo, "nonexistent", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okBad && badJson != null);
        Assert.Contains("unknown_command", badJson);

        var (okMissing, _) = ToolboxRpcClient.TryCall(repo, "ping", timeoutMs: 100, pipeNameOverride: pipeName + "-missing");
        Assert.False(okMissing);

        var (okStatus, statusJson) = ToolboxRpcClient.TryCall(repo, "status", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(okStatus && statusJson != null);
        Assert.Contains("\"ok\":true", statusJson);

        var (okTrans, transJson) = ToolboxRpcClient.TryCallPayload(repo, new { cmd = "translate", text = "12345" }, 2000, 2000, pipeName);
        Assert.True(okTrans && transJson != null);
        Assert.Contains("\"identity\"", transJson);
    }

    [Fact]
    public void ConfigTransferService_ExportPreviewApplyAndAesGcmSecrets()
    {
        string repo = Path.Combine(_tempRoot, "transfer-repo");
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
        File.WriteAllText(Path.Combine(repo, "tools", "translate", "config.toml"), "max_chars = 2500\n");

        string vaultSrc = Path.Combine(_tempRoot, "vault-src.dpapi");
        string vaultDst = Path.Combine(_tempRoot, "vault-dst.dpapi");
        CredentialStore.SetSecret("openai.api_key", "sk-secret-roundtrip", vaultSrc);

        string plainBundle = ConfigTransferService.ExportBundleJson(repo, includeEncryptedSecrets: false, vaultOverride: vaultSrc);
        Assert.DoesNotContain("sk-secret-roundtrip", plainBundle);
        Assert.DoesNotContain("encrypted_credentials", plainBundle);
        using (var plainDoc = JsonDocument.Parse(plainBundle))
        {
            var rgbMod = plainDoc.RootElement.GetProperty("modules").GetProperty("rgb");
            Assert.False(rgbMod.GetProperty("fields").TryGetProperty("hi75.exe", out _));
            Assert.Contains(rgbMod.GetProperty("skipped").EnumerateArray(), x => x.GetString() == "hi75.exe");
        }

        string encBundle = ConfigTransferService.ExportBundleJson(repo, includeEncryptedSecrets: true, passphrase: "correct horse battery", vaultOverride: vaultSrc);
        Assert.DoesNotContain("sk-secret-roundtrip", encBundle);
        Assert.Contains("encrypted_credentials", encBundle);

        // Mutate max_chars locally so preview detects a diff.
        using (var snap = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repo, "translate")))
        {
            string rev = snap.RootElement.GetProperty("revision").GetString()!;
            ConfigurationBridgeService.ApplyRequestJson(repo, "translate", new { revision = rev, changes = new { max_chars = 1800 } });
        }

        // Remove stale revision from bundle to test value-level apply cleanly.
        string strippedBundle = encBundle.Replace(
            $"\"revision\": \"{JsonDocument.Parse(encBundle).RootElement.GetProperty("modules").GetProperty("translate").GetProperty("revision").GetString()}\"",
            "\"revision\": \"\"");
        using var previewDoc = JsonDocument.Parse(ConfigTransferService.PreviewImportJson(repo, strippedBundle));
        Assert.True(previewDoc.RootElement.GetProperty("preview").GetProperty("has_encrypted_credentials").GetBoolean());
        Assert.True(previewDoc.RootElement.GetProperty("preview").GetProperty("changes").GetArrayLength() >= 1);

        Assert.Throws<InvalidOperationException>(() =>
            ConfigTransferService.ApplyImportJson(repo, strippedBundle, passphrase: "wrong-password", vaultOverride: vaultDst));
        Assert.False(File.Exists(vaultDst));

        ConfigTransferService.ApplyImportJson(repo, strippedBundle, passphrase: "correct horse battery", vaultOverride: vaultDst);
        Assert.Equal("sk-secret-roundtrip", CredentialStore.ResolveSecret("openai.api_key", null, vaultDst));
        using var afterSnap = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repo, "translate"));
        Assert.Equal(2500, afterSnap.RootElement.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == "max_chars").GetProperty("value").GetInt32());
    }

    [Fact]
    public void StatusBridgeService_GetFullDiagnosticsJsonReturnsSchema()
    {
        string repo = RepoLocator.FindRepositoryRoot()!;
        using var doc = JsonDocument.Parse(StatusBridgeService.GetFullDiagnosticsJson(repo, Environment.ProcessId));
        Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        var diags = doc.RootElement.GetProperty("diagnostics").EnumerateArray().ToArray();
        Assert.Equal(3, diags.Length);
        Assert.Contains(diags, d => d.GetProperty("id").GetString() == "translate");
        Assert.Contains(diags, d => d.GetProperty("id").GetString() == "tts");
        Assert.Contains(diags, d => d.GetProperty("id").GetString() == "ocr");
    }

    [Fact]
    public void RdpProfileService_ResolveFallbackAndMissing()
    {
        string repo = Path.Combine(_tempRoot, "rdp-fallback-repo");
        string rdpDir = RdpProfileService.GetRdpDirectory(repo);
        Directory.CreateDirectory(rdpDir);
        File.WriteAllText(Path.Combine(rdpDir, "devbox.rdp"), "full address:s:10.0.0.2\n");

        var (profile, fullPath) = RdpProfileService.ResolveProfile(repo, "devbox");
        Assert.Equal("devbox", profile.Name);
        Assert.Equal(Path.GetFullPath(Path.Combine(rdpDir, "devbox.rdp")), fullPath);
        Assert.Throws<InvalidOperationException>(() => RdpProfileService.ResolveProfile(repo, "nonexistent"));
        Assert.Throws<InvalidOperationException>(() => RdpProfileService.ResolveProfile(repo, "../bad"));
    }

    [Fact]
    public void SceneProfileService_HardwareTriggersCustomScenesAndDiffPreview()
    {
        string repo = Path.Combine(_tempRoot, "scene-hw-repo");
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        File.Copy(Path.Combine(realRepo, "ahk", "shortcuts.ahk"), Path.Combine(repo, "ahk", "shortcuts.ahk"));

        SceneProfileService.SaveRules(repo, new SceneProfileService.SceneAutoRules(
            AutoSwitchEnabled: false,
            GamingProcesses: [],
            PresentationProcesses: [],
            LinkAudioOnScene: false,
            LinkThemeOnScene: false,
            AutoPresentationOnExternalMonitor: true,
            AutoSceneOnBattery: "gaming"));

        Assert.Equal(("apply", "presentation"), SceneProfileService.EvaluateAutoTrigger(repo, "explorer", monitorCount: 2, onAcPower: true));
        Assert.Equal(("apply", "gaming"), SceneProfileService.EvaluateAutoTrigger(repo, "explorer", monitorCount: 1, onAcPower: false));
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "explorer", monitorCount: 1, onAcPower: true).Action);

        // Manual override blocks hardware auto-trigger.
        SceneProfileService.ApplySceneJson(repo, "work", autoTriggered: false);
        Assert.Equal("none", SceneProfileService.EvaluateAutoTrigger(repo, "explorer", monitorCount: 2, onAcPower: false).Action);
        SceneProfileService.RestoreJson(repo);

        var custom = SceneProfileService.CaptureCurrentAsCustomScene(repo, "my_focus", "专注模式", "测试自定义");
        Assert.Equal("my_focus", custom.Id);
        Assert.Contains(SceneProfileService.GetAllScenes(repo), s => s.Id == "my_focus");
        Assert.NotEmpty(SceneProfileService.PreviewSceneDiff(repo, "gaming"));
        Assert.False(SceneProfileService.DeleteCustomScene(repo, "gaming"));
        Assert.True(SceneProfileService.DeleteCustomScene(repo, "my_focus"));
    }

    [Fact]
    public void AxionBoxDoctorService_InspectsSyntheticRepoWithoutLeakingSecrets()
    {
        string repo = Path.Combine(_tempRoot, "doctor-repo");
        string fakePf = Path.Combine(_tempRoot, "doctor-pf");
        string vaultPath = Path.Combine(_tempRoot, "doctor-vault.dpapi");
        Directory.CreateDirectory(Path.Combine(repo, "out", "power-policy"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "ime-hud-winui", "out"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
        File.WriteAllText(Path.Combine(repo, ".python-version"), "3.14\n");
        File.WriteAllText(Path.Combine(repo, "out", "axionbox-cli.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "out", "axionbox-bg.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "out", "CursorSizeHost.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "out", "power-policy", "PowerPolicyHost.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "tools", "ime-hud-winui", "out", "ImeHudWinUi.exe"), "stub");
        File.WriteAllText(Path.Combine(repo, "tools", "translate", "config.toml"), "engine = \"broken\n");
        CredentialStore.SetSecret("openai.api_key", "SUPER_SECRET_TOKEN_XYZ", vaultPath);

        var badReport = AxionBoxDoctorService.Run(repo, probeRpc: false, programFilesOverride: fakePf, vaultPathOverride: vaultPath);
        Assert.Equal(1, badReport.Version);
        Assert.Contains(badReport.Checks, c => c.Id == "binaries" && c.Status == "ok");
        Assert.Contains(badReport.Checks, c => c.Id == "python-runtimes");
        Assert.Contains(badReport.Checks, c => c.Id == "power-policy-sync");
        Assert.Contains(badReport.Checks, c => c.Id == "credentials" && c.Status == "ok");
        Assert.Contains(badReport.Checks, c => c.Id == "configs" && c.Status == "fail");
        Assert.DoesNotContain("SUPER_SECRET_TOKEN_XYZ", AxionBoxDoctorService.ToJson(badReport));
        Assert.DoesNotContain("SUPER_SECRET_TOKEN_XYZ", AxionBoxDoctorService.FormatText(badReport));

        File.WriteAllText(Path.Combine(repo, "tools", "translate", "config.toml"), "engine = \"google_gtx\"\n");
        var goodReport = AxionBoxDoctorService.Run(repo, probeRpc: false, programFilesOverride: fakePf, vaultPathOverride: vaultPath);
        Assert.Contains(goodReport.Checks, c => c.Id == "configs" && c.Status == "ok");
        Assert.Equal(0, goodReport.FailCount);

        var sherpaBefore = AxionBoxDoctorService.GetSherpaTtsStatus(repo);
        Assert.False(sherpaBefore.ModelsReady);
        Directory.CreateDirectory(sherpaBefore.ModelDir);
        File.WriteAllText(Path.Combine(sherpaBefore.ModelDir, "model.int8.onnx"), "stub");
        File.WriteAllText(Path.Combine(sherpaBefore.ModelDir, "voices.bin"), "stub");
        File.WriteAllText(Path.Combine(sherpaBefore.ModelDir, "tokens.txt"), "stub");
        Assert.True(AxionBoxDoctorService.GetSherpaTtsStatus(repo).ModelsReady);
    }

    [Fact]
    public async Task ToolboxRpc_ConcurrentCallsAndNewRoutes()
    {
        string repo = Path.Combine(_tempRoot, "rpc-concurrent-repo");
        string rdpDir = RdpProfileService.GetRdpDirectory(repo);
        Directory.CreateDirectory(rdpDir);
        File.WriteAllText(Path.Combine(rdpDir, "devbox.rdp"), "full address:s:10.0.0.2\n");
        string pipeName = $"AxionBox-RpcTest-{Guid.NewGuid():N}";
        using var server = new AxionBoxRpcServer(repo, pipeName);

        var tasks = new[]
        {
            Task.Run(() => ToolboxRpcClient.TryCall(repo, "ping", timeoutMs: 2000, pipeNameOverride: pipeName)),
            Task.Run(() => ToolboxRpcClient.TryCall(repo, "status", timeoutMs: 2000, pipeNameOverride: pipeName)),
            Task.Run(() => ToolboxRpcClient.TryCallPayload(repo, new { cmd = "rdp-resolve", target = "devbox" }, connectTimeoutMs: 2000, readTimeoutMs: 2000, pipeNameOverride: pipeName)),
            Task.Run(() => ToolboxRpcClient.TryCall(repo, "doctor", timeoutMs: 2000, pipeNameOverride: pipeName)),
        };

        var results = await Task.WhenAll(tasks);
        Assert.All(results, r =>
        {
            Assert.True(r.Connected);
            Assert.False(string.IsNullOrWhiteSpace(r.ResponseJson));
        });
        using (var ping = JsonDocument.Parse(results[0].ResponseJson!))
            Assert.True(ping.RootElement.GetProperty("ok").GetBoolean());
        using (var status = JsonDocument.Parse(results[1].ResponseJson!))
            Assert.True(status.RootElement.GetProperty("ok").GetBoolean());
        using (var rdp = JsonDocument.Parse(results[2].ResponseJson!))
        {
            Assert.True(rdp.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("devbox", rdp.RootElement.GetProperty("name").GetString());
        }
        using (var doctor = JsonDocument.Parse(results[3].ResponseJson!))
            Assert.Equal(1, doctor.RootElement.GetProperty("version").GetInt32());
    }

    [Fact]
    public void ToolboxRpc_ThemeReloadInvokesHostedCallback()
    {
        string repo = Path.Combine(_tempRoot, "rpc-theme-reload-repo");
        Directory.CreateDirectory(repo);
        string pipeName = $"AxionBox-RpcTheme-{Guid.NewGuid():N}";
        int calls = 0;
        using var server = new AxionBoxRpcServer(repo, pipeName, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(true);
        });

        var (connected, json) = ToolboxRpcClient.TryCall(repo, "theme-reload", timeoutMs: 2000, pipeNameOverride: pipeName);
        Assert.True(connected);
        Assert.False(string.IsNullOrWhiteSpace(json));
        using var doc = JsonDocument.Parse(json!);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("hosted").GetBoolean());
        Assert.Equal(1, calls);
    }

    [Fact]
    public void PreferencesBridge_AcceptsOpenAiOllamaAndSherpaEngines()
    {
        string repo = Path.Combine(_tempRoot, "prefs-engines-repo");
        Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "tts"));

        foreach (string eng in new[] { "openai", "ollama" })
        {
            using var snap = JsonDocument.Parse(PreferencesBridgeService.GetSnapshotJson(repo));
            string rev = snap.RootElement.GetProperty("revision").GetString()!;
            using var saved = JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
            {
                revision = rev,
                changes = new { translate = new { engine = eng } }
            }));
            Assert.Equal(eng, saved.RootElement.GetProperty("values").GetProperty("translate").GetProperty("engine").GetString());
        }

        using (var snap = JsonDocument.Parse(PreferencesBridgeService.GetSnapshotJson(repo)))
        {
            string rev = snap.RootElement.GetProperty("revision").GetString()!;
            using var saved = JsonDocument.Parse(PreferencesBridgeService.ApplyRequestJson(repo, new
            {
                revision = rev,
                changes = new { tts = new { engine = "sherpa" } }
            }));
            Assert.Equal("sherpa", saved.RootElement.GetProperty("values").GetProperty("tts").GetProperty("engine").GetString());

            string nextRev = saved.RootElement.GetProperty("revision").GetString()!;
            Assert.Throws<InvalidOperationException>(() => PreferencesBridgeService.ApplyRequestJson(repo, new
            {
                revision = nextRev,
                changes = new { translate = new { engine = "invalid_engine" } }
            }));
        }
    }

    [Fact]
    public void ConfigurationBridge_RejectsWriteToReadonlyHi75Exe()
    {
        string repo = Path.Combine(_tempRoot, "cfg-ro-rgb-repo");
        string rgbDir = Path.Combine(repo, "tools", "rgb");
        Directory.CreateDirectory(rgbDir);
        File.WriteAllText(Path.Combine(rgbDir, "config.toml"), "[hi75]\nexe = \"dist/hi75/hi75.exe\"\n");

        using var snap = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repo, "rgb"));
        string rev = snap.RootElement.GetProperty("revision").GetString()!;
        var hi75Field = snap.RootElement.GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("key").GetString() == "hi75.exe");
        Assert.True(hi75Field.GetProperty("readonly").GetBoolean());

        var ex = Assert.Throws<InvalidOperationException>(() =>
            ConfigurationBridgeService.ApplyRequestJson(repo, "rgb", new
            {
                revision = rev,
                changes = new Dictionary<string, object> { ["hi75.exe"] = "other.exe" }
            }));
        Assert.Equal("invalid_field", ex.Message);
    }

    [Fact]
    public void AxionBoxDoctorService_IsSystemPrincipalXmlIdentifiesSystemAndUserAccounts()
    {
        Assert.True(AxionBoxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>S-1-5-18</UserId></Principal></Principals></Task>"));
        Assert.True(AxionBoxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>NT AUTHORITY\\SYSTEM</UserId></Principal></Principals></Task>"));
        Assert.True(AxionBoxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>system</UserId></Principal></Principals></Task>"));
        Assert.False(AxionBoxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>STYX\\Jie</UserId></Principal></Principals></Task>"));
        Assert.False(AxionBoxDoctorService.IsSystemPrincipalXml("<Task><Principals><Principal><UserId>Jie</UserId></Principal></Principals></Task>"));
        Assert.False(AxionBoxDoctorService.IsSystemPrincipalXml(""));
    }

    [Fact]
    public void WatchdogService_TryRecoverPausedRgbHonorsStaleThreshold()
    {
        string repo = Path.Combine(_tempRoot, "wd-rgb-repo");
        string tmp = Path.Combine(repo, ".tmp");
        Directory.CreateDirectory(tmp);
        string marker = Path.Combine(tmp, "rgb-paused-by-build.flag");
        File.WriteAllText(marker, "{\"taskWasRunning\":true}");

        var wd = new WatchdogService(repo);
        var started = new List<string>();

        // Fresh marker must not trigger while a build may still be running.
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow);
        bool freshResult = wd.TryRecoverPausedRgb(TimeSpan.FromSeconds(30), t => started.Add(t), () => false);
        Assert.False(freshResult);
        Assert.Empty(started);
        Assert.True(File.Exists(marker));

        // Stale marker must recover AxionBox-RgbAmbient and clear itself when writer is idle.
        File.SetLastWriteTimeUtc(marker, DateTime.UtcNow.AddMinutes(-2));
        bool staleResult = wd.TryRecoverPausedRgb(TimeSpan.FromSeconds(30), t => started.Add(t), () => false);
        Assert.True(staleResult);
        Assert.Equal(["AxionBox-RgbAmbient"], started);
        Assert.False(File.Exists(marker));

        // Active writer clears marker without restarting AxionBox-RgbAmbient.
        started.Clear();
        File.WriteAllText(marker, "{\"taskWasRunning\":true}");
        bool activeResult = wd.TryRecoverPausedRgb(TimeSpan.FromSeconds(30), t => started.Add(t), () => true);
        Assert.False(activeResult);
        Assert.Empty(started);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void ConfigurationBridge_SchemaKeysMatchPythonSchema()
    {
        string? repoRoot = RepoLocator.FindRepositoryRoot();
        if (string.IsNullOrEmpty(repoRoot)) return;
        string pyScript = Path.Combine(repoRoot, "tools", "configuration_schema.py");
        if (!File.Exists(pyScript)) return;

        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "python",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("import json,sys;sys.path.insert(0,sys.argv[1]);import configuration_schema as s;print(json.dumps({k:[f['key'] for f in v['fields']] for k,v in s.MODULES.items()}))");
        psi.ArgumentList.Add(Path.Combine(repoRoot, "tools"));

        using var proc = System.Diagnostics.Process.Start(psi);
        if (proc == null) return;
        string stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(10000);
        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return;

        using var pyDoc = JsonDocument.Parse(stdout);
        foreach (var moduleProp in pyDoc.RootElement.EnumerateObject())
        {
            string module = moduleProp.Name;
            var pyKeys = moduleProp.Value.EnumerateArray().Select(e => e.GetString() ?? "").OrderBy(x => x, StringComparer.Ordinal).ToList();
            using var csDoc = JsonDocument.Parse(ConfigurationBridgeService.GetSnapshotJson(repoRoot, module));
            var csKeys = csDoc.RootElement.GetProperty("fields").EnumerateArray().Select(e => e.GetProperty("key").GetString() ?? "").OrderBy(x => x, StringComparer.Ordinal).ToList();
            Assert.Equal(pyKeys, csKeys);
        }
    }

    [Fact]
    public void SupportBundleService_CreatesRedactedZipAndRefusesOverwrite()
    {
        string repo = Path.Combine(_tempRoot, "bundle-repo");
        Directory.CreateDirectory(Path.Combine(repo, "out"));
        Directory.CreateDirectory(Path.Combine(repo, "tools", "translate"));
        File.WriteAllText(
            Path.Combine(repo, "tools", "translate", "translate.log"),
            "[2026-12-29 12:00:00] metric id=1 status=ok elapsed_ms=320 engine=tencent cached=0 fallback=none total=1 completed=1 failed=0 resumed=0\n"
            + "[2026-12-29 12:00:00] engine-route id=1 engine=tencent calls=1 failed=0 cached=0 skipped=0 elapsed_ms=310 kind=none\n"
            + "[2026-12-29 12:00:01] debug raw text SECRET_TOKEN_SHOULD_NEVER_LEAK\n");
        string zipPath = Path.Combine(_tempRoot, "support-bundle-test.zip");

        string created = SupportBundleService.CreateBundle(repo, zipPath, probeRpc: false);
        Assert.Equal(Path.GetFullPath(zipPath), created);
        Assert.True(File.Exists(created));

        using (var zip = System.IO.Compression.ZipFile.OpenRead(created))
        {
            var names = zip.Entries.Select(e => e.FullName).OrderBy(x => x).ToList();
            Assert.Equal(["diagnostics-summary.json", "doctor.json", "metadata.json", "status.json"], names);
            using var reader = new StreamReader(zip.GetEntry("metadata.json")!.Open(), Encoding.UTF8);
            string meta = reader.ReadToEnd();
            Assert.Contains("AxionBox", meta);
            Assert.Contains("checkCounts", meta);

            using var sumReader = new StreamReader(zip.GetEntry("diagnostics-summary.json")!.Open(), Encoding.UTF8);
            string sumJson = sumReader.ReadToEnd();
            using var sumDoc = JsonDocument.Parse(sumJson);
            Assert.Equal(1, sumDoc.RootElement.GetProperty("samples").GetInt32());
            Assert.True(sumDoc.RootElement.GetProperty("lastEngineRoutes").TryGetProperty("tencent", out _));
            Assert.True(sumDoc.RootElement.TryGetProperty("ttsCache", out _));

            foreach (var entry in zip.Entries)
            {
                using var er = new StreamReader(entry.Open(), Encoding.UTF8);
                Assert.DoesNotContain("SECRET_TOKEN_SHOULD_NEVER_LEAK", er.ReadToEnd());
            }
        }

        Assert.Throws<IOException>(() => SupportBundleService.CreateBundle(repo, zipPath, probeRpc: false));
    }

}
