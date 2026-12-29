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
    public void ShakeDetector_TriggersOnShakeAndRejectsLinearFlick()
    {
        var d = new ShakeDetector();
        bool linearTriggered = false;
        for (int i = 0; i < 20; i++)
            if (d.ObserveDelta(25, 2, i * 16L, false, false)) linearTriggered = true;
        Assert.False(linearTriggered);

        d.Reset();
        bool shakeTriggered = false;
        for (int i = 0; i < 24; i++)
        {
            double dx = (i % 4 < 2) ? 45.0 : -45.0;
            if (d.ObserveDelta(dx, 2.0, 1000 + i * 18L, false, false)) { shakeTriggered = true; break; }
        }
        Assert.True(shakeTriggered);
    }

    [Fact]
    public void PowerPolicyHost_LoadConfigParsesRepoSecondsKeysAndWakeKeep()
    {
        string repo = RepoLocator.FindRepositoryRoot()!;
        string realCfg = Path.Combine(repo, "tools", "power-policy", "config.toml");
        var cfg = AxionBox.PowerPolicyHost.Program.LoadConfig(realCfg);
        Assert.Equal(600u, cfg.AcVideoSec);
        Assert.Equal(600u, cfg.DcVideoSec);
        Assert.Equal(1800u, cfg.DcStandbySec);
        Assert.Equal(3600u, cfg.DcHibernateSec);
        Assert.NotEmpty(cfg.WakeWhitelist);

        string customCfg = Path.Combine(_tempRoot, "power-custom.toml");
        File.WriteAllText(customCfg, "[general]\ninterval_seconds = 3\n[power]\nac_standby_seconds = 120\ndc_hibernate_seconds = 7200\n[wake]\nkeep = \"USB Receiver;TrackPoint\"\n");
        var c = AxionBox.PowerPolicyHost.Program.LoadConfig(customCfg);
        Assert.Equal(3, c.IntervalSeconds);
        Assert.Equal(120u, c.AcStandbySec);
        Assert.Equal(7200u, c.DcHibernateSec);
        Assert.Equal(["USB Receiver", "TrackPoint"], c.WakeWhitelist);
    }

    [Fact]
    public void PowerPolicyHost_WakeJournalWriteAheadPartialRestoreAndCorruptRefusal()
    {
        string journal = Path.Combine(_tempRoot, "wake-disabled-devices.json");
        var recorded = AxionBox.PowerPolicyHost.Program.RecordWakeDisabledJournal(journal, ["DevA", "DevB", "deva"]);
        Assert.Equal(2, recorded.Count);
        Assert.True(File.Exists(journal));

        // Partial restore keeps failed device and drops succeeded device.
        AxionBox.PowerPolicyHost.Program.ReconcileWakeRestoreJournal(journal, dev => dev != "DevB");
        Assert.True(File.Exists(journal));
        string remaining = File.ReadAllText(journal);
        Assert.DoesNotContain("DevA", remaining);
        Assert.Contains("DevB", remaining);

        // Full restore removes journal cleanly.
        AxionBox.PowerPolicyHost.Program.ReconcileWakeRestoreJournal(journal, _ => true);
        Assert.False(File.Exists(journal));

        // Corrupt journal throws and is preserved (never silently overwritten).
        File.WriteAllText(journal, "{corrupt");
        Assert.ThrowsAny<Exception>(() => AxionBox.PowerPolicyHost.Program.RecordWakeDisabledJournal(journal, ["DevC"]));
        Assert.Equal("{corrupt", File.ReadAllText(journal));
    }

    [Fact]
    public void WindowsNativeOcrService_CreateEngineDoesNotThrow()
    {
        var ex = Record.Exception(() => AxionBox.Core.Ocr.WindowsNativeOcrService.CreateEngine("en-US"));
        Assert.Null(ex);
    }

    [Fact]
    public void PowerPolicyHost_ComputeConfigFingerprintChangesOnEdit()
    {
        string cfgPath = Path.Combine(_tempRoot, "power-fp.toml");
        Assert.Equal("", AxionBox.PowerPolicyHost.Program.ComputeConfigFingerprint(cfgPath));
        File.WriteAllText(cfgPath, "[power]\nac_standby_seconds = 0\n");
        string h1 = AxionBox.PowerPolicyHost.Program.ComputeConfigFingerprint(cfgPath);
        Assert.Equal(64, h1.Length);
        Assert.Equal(h1, AxionBox.PowerPolicyHost.Program.ComputeConfigFingerprint(cfgPath));
        File.WriteAllText(cfgPath, "[power]\nac_standby_seconds = 600\n");
        string h2 = AxionBox.PowerPolicyHost.Program.ComputeConfigFingerprint(cfgPath);
        Assert.NotEqual(h1, h2);
    }

    [Fact]
    public void FindMouseService_ComputesExactAhkFnv1aPipeNameAndShakeDetectorMatches()
    {
        string p1 = AxionBox.Core.Input.FindMouseService.ComputeAhkPipeName(@"C:\Users\Jie\Projects\axionbox");
        string p2 = AxionBox.Core.Input.FindMouseService.ComputeAhkPipeName(@"c:\users\jie\projects\axionbox\");
        Assert.Equal(p1, p2);
        Assert.StartsWith("AxionBox-FindMouse-", p1, StringComparison.Ordinal);
        Assert.Equal("AxionBox-FindMouse-".Length + 8, p1.Length);

        // Verify exact FNV-1a 32-bit hash against known algorithm
        byte[] utf8 = Encoding.UTF8.GetBytes(@"c:\users\jie\projects\axionbox");
        uint expected = 2166136261u;
        foreach (byte b in utf8)
        {
            expected ^= b;
            expected *= 16777619u;
        }
        Assert.Equal($"AxionBox-FindMouse-{expected:x8}", p1);

        var detector = new AxionBox.Core.Input.FindMouseShakeDetector();
        bool triggered = false;
        for (int i = 0; i < 24; i++)
        {
            double dx = (i % 4 < 2) ? 45.0 : -45.0;
            if (detector.ObserveDelta(dx, 2.0, i * 18L, false, false))
            {
                triggered = true;
                break;
            }
        }
        Assert.True(triggered);
    }

    [Fact]
    public void PowerPolicyHost_LidLockTransitionRespectsModeCaffeineAndExternalMonitor()
    {
        string customCfg = Path.Combine(_tempRoot, "power-lock-open.toml");
        File.WriteAllText(customCfg, "[caffeine]\nlock_on_lid = \"open\"\nskip_lock_with_external_monitor = true\n");
        var parsed = AxionBox.PowerPolicyHost.Program.LoadConfig(customCfg);
        Assert.Equal("open", parsed.LockOnLid);
        Assert.True(parsed.SkipLockWithExternalMonitor);

        string defaultCfg = Path.Combine(_tempRoot, "power-lock-default.toml");
        File.WriteAllText(defaultCfg, "[general]\ninterval_seconds = 1\n");
        var def = AxionBox.PowerPolicyHost.Program.LoadConfig(defaultCfg);
        Assert.Equal("close", def.LockOnLid);
        Assert.False(def.SkipLockWithExternalMonitor);

        string invalidCfg = Path.Combine(_tempRoot, "power-lock-invalid.toml");
        File.WriteAllText(invalidCfg, "[caffeine]\nlock_on_lid = \"bogus\"\n");
        Assert.Equal("close", AxionBox.PowerPolicyHost.Program.LoadConfig(invalidCfg).LockOnLid);

        // No false lock on unknown startup state or when Caffeine is off.
        Assert.False(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "close", false, null, 0, 1));
        Assert.False(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(false, "close", false, 1, 0, 1));

        // close mode locks only on 1 -> 0.
        Assert.True(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "close", false, 1, 0, 1));
        Assert.False(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "close", false, 0, 1, 1));
        Assert.False(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "close", false, 0, 0, 1));

        // open mode locks only on 0 -> 1.
        Assert.True(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "open", false, 0, 1, 1));
        Assert.False(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "open", false, 1, 0, 1));

        // off mode never locks.
        Assert.False(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "off", false, 1, 0, 1));
        Assert.False(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "off", false, 0, 1, 1));

        // External monitor skip suppresses lock when monitorCount > 1.
        Assert.False(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "close", true, 1, 0, 2));
        Assert.True(AxionBox.PowerPolicyHost.Program.ShouldLockForLidTransition(true, "close", true, 1, 0, 1));
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
