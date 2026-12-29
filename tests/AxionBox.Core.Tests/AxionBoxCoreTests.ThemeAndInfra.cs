using AxionBox.Core.Config;
using AxionBox.Core.SystemInfra;
using AxionBox.Core.Theme;
using Xunit;

namespace AxionBox.Core.Tests;

public sealed partial class AxionBoxCoreTests
{
    [Fact]
    public void RollingLogger_SanitizesLogInjectionAndRotatesAtCap()
    {
        string sanitized = RollingLogger.Sanitize("a\r\nb\tc\0d");
        Assert.DoesNotContain('\r', sanitized);
        Assert.DoesNotContain('\n', sanitized);
        Assert.DoesNotContain('\t', sanitized);
        Assert.DoesNotContain('\0', sanitized);
        Assert.Equal("a  b cd", sanitized);

        string logPath = Path.Combine(_tempRoot, "rolling-test.log");
        var logger = new RollingLogger(logPath, maxBytes: 16 * 1024);
        string payload = new('x', 300);
        for (int i = 0; i < 130; i++)
            logger.Info(payload);

        Assert.True(File.Exists(logPath));
        Assert.True(File.Exists(logPath + ".1"));
        Assert.True(new FileInfo(logPath).Length < new FileInfo(logPath + ".1").Length + 4096);
    }

    [Fact]
    public void WallpaperLockScreenService_ResolvesModeSubdirsAndCyclesDeterministically()
    {
        string wpRoot = Path.Combine(_tempRoot, "wallpapers");
        string lightDir = Path.Combine(wpRoot, "light");
        string darkDir = Path.Combine(wpRoot, "dark");
        Directory.CreateDirectory(lightDir);
        Directory.CreateDirectory(darkDir);

        string l1 = Path.Combine(lightDir, "a.jpg");
        string l2 = Path.Combine(lightDir, "b.png");
        File.WriteAllBytes(l1, [1]);
        File.WriteAllBytes(l2, [2]);
        File.WriteAllText(Path.Combine(lightDir, "ignore.txt"), "nope");

        string d1 = Path.Combine(darkDir, "d1.webp");
        string d2 = Path.Combine(darkDir, "d2.jpg");
        File.WriteAllBytes(d1, [3]);
        File.WriteAllBytes(d2, [4]);

        var lightPool = WallpaperLockScreenService.GetWallpaperPool(wpRoot, ThemeMode.Light);
        Assert.Equal([l1, l2], lightPool);
        var darkPool = WallpaperLockScreenService.GetWallpaperPool(wpRoot, ThemeMode.Dark);
        Assert.Equal([d1, d2], darkPool);

        Assert.Equal(l2, WallpaperLockScreenService.SelectNextWallpaper(wpRoot, ThemeMode.Light, l1));
        Assert.Equal(l1, WallpaperLockScreenService.SelectNextWallpaper(wpRoot, ThemeMode.Light, l2));
        Assert.Null(WallpaperLockScreenService.SelectNextWallpaper(Path.Combine(_tempRoot, "missing-wp"), ThemeMode.Light));

        // Fallback to flat root directory when no mode subdir exists.
        string flatDir = Path.Combine(_tempRoot, "wallpapers-flat");
        Directory.CreateDirectory(flatDir);
        string f1 = Path.Combine(flatDir, "one.bmp");
        File.WriteAllBytes(f1, [5]);
        Assert.Equal([f1], WallpaperLockScreenService.GetWallpaperPool(flatDir, ThemeMode.Dark));
    }

    [Fact]
    public async Task ThemeSchedulerEngine_LoadsConfigHonorsDisabledGateAndComputesFixedSchedule()
    {
        string repo = Path.Combine(_tempRoot, "theme-engine-repo");
        string cfgDir = Path.Combine(repo, "tools", "theme-scheduler");
        Directory.CreateDirectory(cfgDir);
        File.WriteAllText(
            Path.Combine(cfgDir, "config.toml"),
            "[schedule]\ntrigger_mode = \"fixed\"\nfixed_light_time = \"07:30\"\nfixed_dark_time = \"18:45\"\n");

        var engine = new ThemeSchedulerEngine(repo);
        Assert.True(engine.IsEnabled());

        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.FromHours(8));
        var (today, tomorrow) = await engine.ComputeSchedulePairAsync(now);
        Assert.Equal(7, today.SunriseLocal.Hour);
        Assert.Equal(30, today.SunriseLocal.Minute);
        Assert.Equal(18, today.SunsetLocal.Hour);
        Assert.Equal(45, today.SunsetLocal.Minute);
        Assert.Equal(today.Date.AddDays(1), tomorrow.Date);

        AtomicFile.WriteTextAtomic(
            ControlsStore.GetControlsPath(repo),
            "{\"version\":1,\"module_theme_enabled\":false}");
        Assert.False(engine.IsEnabled());

        var res = await engine.ApplyModeAsync(ThemeMode.Dark, force: false);
        Assert.False(res.Applied);
        Assert.Equal("module_disabled", res.Summary);
    }

    [Fact]
    public void ToastService_UsesAxionBoxAumidAndEscapesXml()
    {
        Assert.Equal("AxionBox", ToastService.DefaultAppId);
        Assert.Equal("axionbox", ToastService.DefaultTag);
        Assert.Equal("axionbox", ToastService.DefaultGroup);

        string silentXml = ToastService.BuildToastXml("A & <B>", "Line \"1\"", silent: true);
        Assert.Contains("&amp;", silentXml);
        Assert.Contains("&lt;B&gt;", silentXml);
        Assert.Contains("&quot;1&quot;", silentXml);
        Assert.Contains("<audio silent=\"true\"/>", silentXml);

        string loudXml = ToastService.BuildToastXml("Hi", "Body", silent: false);
        Assert.DoesNotContain("<audio silent=\"true\"/>", loudXml);

        _ = ToastService.EnsureAumidRegistered();
    }
}
