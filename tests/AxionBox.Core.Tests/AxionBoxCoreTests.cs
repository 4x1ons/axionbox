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

public sealed partial class AxionBoxCoreTests : IDisposable
{
    private readonly string _tempRoot;

    public AxionBoxCoreTests()
    {
        string tempBase = RepoLocator.FindRepositoryRoot() is { } repo
            ? Path.Combine(repo, ".tmp")
            : Path.GetTempPath();
        _tempRoot = Path.Combine(tempBase, $"axionbox-xunit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }


    [Fact]
    public void RepoLocator_CanonicalizationAndHashStability()
    {
        string h1 = RepoLocator.ComputeRepoHashHex(@"C:\Projects\My Tools\");
        string h2 = RepoLocator.ComputeRepoHashHex(@"c:\projects\my tools");
        Assert.Equal(h1, h2);
        Assert.Equal(16, h1.Length);
    }

    [Fact]
    public void AtomicFile_WriteReadBoundedAndSizeLimit()
    {
        string f = Path.Combine(_tempRoot, "atomic.txt");
        AtomicFile.WriteTextAtomic(f, "你好 Toolbox");
        Assert.Equal("你好 Toolbox", AtomicFile.ReadTextBounded(f));
        Assert.Throws<InvalidDataException>(() => AtomicFile.ReadBytesBounded(f, 4));
    }

    [Fact]
    public void TomlDocumentStore_PreservesCommentsBomAndLiteralPaths()
    {
        string sample = "# header\r\n[caffeine]\r\ncoffee_dir = \"%LOCALAPPDATA%\\coffee\" # inline note\r\n[wake]\r\ndisable_devices = true\r\nkeep = [\"*键盘*\", \"*Mouse*\"]\r\n";
        byte[] utf8Bom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(sample)];
        var doc = TomlDocumentStore.Parse(utf8Bom, literalBackslashStrings: true);
        Assert.Equal(@"%LOCALAPPDATA%\coffee", doc.GetString("caffeine.coffee_dir"));
        Assert.True(doc.GetBool("wake.disable_devices"));
        Assert.Equal(2, doc.GetStringArray("wake.keep").Length);

        byte[] updated = TomlDocumentStore.RenderUpdates(utf8Bom, new Dictionary<string, object>
        {
            ["wake.disable_devices"] = false,
            ["wake.disable_timers"] = true
        }, literalBackslashStrings: true);

        Assert.True(updated[0] == 0xEF && updated[1] == 0xBB && updated[2] == 0xBF);
        string text = Encoding.UTF8.GetString(updated, 3, updated.Length - 3);
        Assert.Contains("# inline note", text);
        var doc2 = TomlDocumentStore.Parse(updated, literalBackslashStrings: true);
        Assert.False(doc2.GetBool("wake.disable_devices"));
        Assert.True(doc2.GetBool("wake.disable_timers"));
    }

    [Fact]
    public void ControlsStore_CanonicalizesAmpersandAndForwardsUnknownKeys()
    {
        Assert.Equal("~CapsLock & s", ControlsStore.CanonicalizeBinding("~CapsLock&s"));
        Assert.Equal("~CapsLock & Esc", ControlsStore.CanonicalizeBinding("  ~CapsLock   &   Escape "));
        Assert.Throws<ArgumentException>(() => ControlsStore.CanonicalizeBinding("~CapsLock & ^s"));

        string fakeRepo = Path.Combine(_tempRoot, "repo-controls");
        Directory.CreateDirectory(fakeRepo);
        AtomicFile.WriteTextAtomic(ControlsStore.GetControlsPath(fakeRepo),
            "{\"version\":1,\"module_audio_enabled\":false,\"future_unknown_key\":true}");
        Assert.False(ControlsStore.IsModuleEnabled(fakeRepo, "audio"));
        Assert.True(ControlsStore.IsModuleEnabled(fakeRepo, "theme"));
    }

    [Fact]
    public void CredentialStore_DpapiEncryptDecryptRoundtrip()
    {
        string vault = Path.Combine(_tempRoot, "creds.dpapi");
        CredentialStore.SetSecret("tencent.secret_key", "s3cr3t-value-测试", vault);
        byte[] cipher = File.ReadAllBytes(vault);
        Assert.DoesNotContain("s3cr3t-value", Encoding.UTF8.GetString(cipher));
        Assert.Equal("s3cr3t-value-测试", CredentialStore.ResolveSecret("tencent.secret_key", null, vault));
    }

    [Fact]
    public void SunScheduleCalculator_OfflineNoaaMathShanghai()
    {
        var tz = TimeZoneInfo.CreateCustomTimeZone("CST", TimeSpan.FromHours(8), "CST", "CST");
        var res = SunScheduleCalculator.ComputeNoaaLocal(new DateOnly(2026, 6, 21), 31.2304, 121.4737, tz);
        Assert.NotNull(res);
        Assert.InRange(res!.Value.Sunrise.Hour, 4, 5);
        Assert.InRange(res.Value.Sunset.Hour, 18, 19);
    }

    [Fact]
    public void CursorSchemeService_PreservesThemeEncodings()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var roles = new Dictionary<string, string> { ["Arrow"] = @"C:\Cursors\arrow.cur" };

        foreach (var (name, enc, withBom) in new (string, Encoding, bool)[]
        {
            ("utf16", new UnicodeEncoding(false, true), true),
            ("utf8bom", new UTF8Encoding(true), true),
            ("ansi", Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.ANSICodePage), false)
        })
        {
            string file = Path.Combine(_tempRoot, $"{name}.theme");
            string displayName = enc.GetString(enc.GetBytes("中文主题")) == "中文主题"
                ? "中文主题"
                : (enc.GetString(enc.GetBytes("Thème Français")) == "Thème Français" ? "Thème Français" : "CustomTheme");
            string content = $"[Theme]\r\nDisplayName={displayName}\r\n[Control Panel\\Cursors]\r\nArrow=old.cur\r\nDefaultValue=Old\r\n";
            byte[] pre = withBom ? enc.GetPreamble() : [];
            byte[] body = enc.GetBytes(content);
            File.WriteAllBytes(file, [.. pre, .. body]);

            Assert.True(CursorSchemeService.SyncThemeFileCursors(file, roles, "Cursor Concept 3 Light"), $"{name} sync failed");
            byte[] after = File.ReadAllBytes(file);
            var (detEnc, detPre) = CursorSchemeService.DetectThemeEncoding(after);
            Assert.Equal(pre.Length, detPre);
            string decoded = detEnc.GetString(after, detPre, after.Length - detPre);
            Assert.Contains($"DisplayName={displayName}", decoded);
            Assert.Contains(@"Arrow=C:\Cursors\arrow.cur", decoded);
        }
    }

    [Fact]
    public void CaptureService_TemplateSanitizationAndAtomicUniqueCopy()
    {
        string rendered = CaptureService.RenderDestinationName("{mode}-{name}-bad:name*", CaptureMode.Screenshot, @"C:\src\shot.png");
        Assert.EndsWith(".png", rendered);
        Assert.DoesNotContain(":", rendered);
        Assert.DoesNotContain("*", rendered);

        string src = Path.Combine(_tempRoot, "shot.png");
        File.WriteAllText(src, "png-bytes");
        string dstDir = Path.Combine(_tempRoot, "extra");
        string p1 = CaptureService.CopyToExtraDirectoryAtomic(src, dstDir, "fixed", CaptureMode.Screenshot);
        string p2 = CaptureService.CopyToExtraDirectoryAtomic(src, dstDir, "fixed", CaptureMode.Screenshot);
        Assert.NotEqual(p1, p2);
        Assert.True(File.Exists(p1) && File.Exists(p2));
    }

    [Fact]
    public void AudioSwitcherService_KeywordAndExclusionMatching()
    {
        var devices = new[]
        {
            new AudioDeviceInfo("1", "耳机 (Jie's AirPods Hands-Free AG Audio)", false, 1),
            new AudioDeviceInfo("2", "耳机 (Jie's AirPods 立体声)", false, 1),
            new AudioDeviceInfo("3", "G27Q2 (NVIDIA High Definition Audio)", true, 1)
        };
        var hit = AudioSwitcherService.FindMatch(devices, ["AirPods"], ["Hands-Free"]);
        Assert.Equal("2", hit?.Id);
    }

    [Fact]
    public void ProcessIdentity_QuoteCommandLineArgHandlesTrailingBackslashAndQuotes()
    {
        string q = ProcessIdentity.QuoteCommandLineArg(@"C:\My Dir\");
        Assert.Equal("\"C:\\My Dir\\\\\"", q);
    }

    [Fact]
    public async Task CaptureService_SessionCorrelatedWatchWritesReceipt()
    {
        string repo = Path.Combine(_tempRoot, "cap-watch-repo");
        string watchDir = Path.Combine(repo, "watch");
        string extraDir = Path.Combine(repo, "extra");
        string stateDir = Path.Combine(repo, ".axionbox-state");
        Directory.CreateDirectory(watchDir);
        Directory.CreateDirectory(stateDir);
        string tok = "fedcba9876543210fedcba9876543210";
        var started = DateTimeOffset.UtcNow;
        var deadline = started.AddSeconds(10);
        File.WriteAllText(Path.Combine(stateDir, "capture-screenshot.json"),
            JsonSerializer.Serialize(new
            {
                version = 1,
                id = tok,
                mode = "Screenshot",
                startedUtc = started.ToString("O"),
                deadlineUtc = deadline.ToString("O"),
                options = new
                {
                    CopyToClipboard = false,
                    ExtraDirectory = extraDir,
                    NameTemplate = "{mode}-{guid8}",
                    AfterAction = "none"
                }
            }));

        var svc = new CaptureService(repo);
        var watchTask = svc.WatchAndProcessAsync(CaptureMode.Screenshot, watchDir, sessionId: tok);
        await Task.Delay(150);
        File.WriteAllBytes(Path.Combine(watchDir, "shot.png"), [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A]);
        var outcome = await watchTask;
        Assert.Equal("completed", outcome.State);
        Assert.Equal("success", outcome.ExtraCopy);
        Assert.False(string.IsNullOrEmpty(outcome.ExtraPath));

        string snap = CaptureActivityService.GetSnapshotJson(repo);
        Assert.Contains("\"state\":\"completed\"", snap);
        Assert.Contains("\"has_file\":true", snap);
    }

    [Fact]
    public void TomlDocumentStore_RoundTripsUnicodeSymbolsEscapesAndIsolatesArrayTables()
    {
        string raw = "[capture]\nname = \"截图+备份&a<b>c\"\nlegacy = \"\\u4E2D\\u6587\\U0001F600\"\n[[items]]\nname = \"should_not_leak\"\n[after]\nflag = true\n";
        var doc = TomlDocumentStore.Parse(Encoding.UTF8.GetBytes(raw));
        Assert.Equal("截图+备份&a<b>c", doc.GetString("capture.name"));
        Assert.Equal("中文😀", doc.GetString("capture.legacy"));
        Assert.DoesNotContain("items.name", doc.Entries.Keys);
        Assert.True(doc.GetBool("after.flag"));

        byte[] updated = TomlDocumentStore.RenderUpdates(Encoding.UTF8.GetBytes(raw), new Dictionary<string, object>
        {
            ["capture.name"] = "路径/中文+测试&1<2>3"
        });
        string rendered = Encoding.UTF8.GetString(updated);
        Assert.Contains("name = \"路径/中文+测试&1<2>3\"", rendered);
        var doc2 = TomlDocumentStore.Parse(updated);
        Assert.Equal("路径/中文+测试&1<2>3", doc2.GetString("capture.name"));

        Assert.Throws<ArgumentException>(() => TomlDocumentStore.SerializeValue("bad\"quote", literalBackslashStrings: true));
    }

    [Fact]
    public void CredentialStore_CacheInvalidatesOnSetSecretAndSaveAll()
    {
        string vault = Path.Combine(_tempRoot, "cred-cache.dpapi");
        CredentialStore.SetSecret("k1", "v1", vault);
        Assert.Equal("v1", CredentialStore.ResolveSecret("k1", null, vault));
        CredentialStore.SetSecret("k1", "v2", vault);
        Assert.Equal("v2", CredentialStore.ResolveSecret("k1", null, vault));
        CredentialStore.SaveAll(new Dictionary<string, string> { ["k1"] = "v3" }, vault);
        Assert.Equal("v3", CredentialStore.ResolveSecret("k1", null, vault));
    }

    [Fact]
    public void TomlDocumentStore_RejectsUnclosedTableHeader()
    {
        Assert.Throws<FormatException>(() => TomlDocumentStore.Parse(Encoding.UTF8.GetBytes("[invalid fixture")));
    }

}
