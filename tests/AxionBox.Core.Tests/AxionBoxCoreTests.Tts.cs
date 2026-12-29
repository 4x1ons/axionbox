using System.Text.Json;
using AxionBox.Core.Ops;
using AxionBox.Core.Tts;
using Xunit;

namespace AxionBox.Core.Tests;

public sealed partial class AxionBoxCoreTests
{
    [Fact]
    public void WindowsNativeTtsService_SegmentsByLanguageCleanly()
    {
        var mixed = WindowsNativeTtsService.SegmentByLanguage("你好 Hello world! 世界");
        Assert.Equal(3, mixed.Count);
        Assert.True(mixed[0].IsChinese);
        Assert.Contains("你好", mixed[0].Text);
        Assert.False(mixed[1].IsChinese);
        Assert.Contains("Hello world!", mixed[1].Text);
        Assert.True(mixed[2].IsChinese);
        Assert.Contains("世界", mixed[2].Text);

        var pureZh = WindowsNativeTtsService.SegmentByLanguage("测试中文语音");
        Assert.Single(pureZh);
        Assert.True(pureZh[0].IsChinese);

        var pureEn = WindowsNativeTtsService.SegmentByLanguage("Testing English TTS.");
        Assert.Single(pureEn);
        Assert.False(pureEn[0].IsChinese);

        Assert.Empty(WindowsNativeTtsService.SegmentByLanguage("12345 !!! ---"));
        Assert.Empty(WindowsNativeTtsService.SegmentByLanguage("   "));
    }

    [Fact]
    public void WindowsNativeTtsService_BuildsEscapedClampedSsml()
    {
        string ssml = WindowsNativeTtsService.BuildSsml(
            "A < B & \"C\" 'D' > E",
            "en-US",
            "+999%",
            "-999Hz",
            "+200%");

        Assert.Contains("rate=\"+100%\"", ssml);
        Assert.Contains("pitch=\"-50Hz\"", ssml);
        Assert.Contains("volume=\"+50%\"", ssml);
        Assert.Contains("&lt;", ssml);
        Assert.Contains("&gt;", ssml);
        Assert.Contains("&amp;", ssml);
        Assert.Contains("&quot;", ssml);
        Assert.Contains("&apos;", ssml);
    }

    [Fact]
    public void WindowsNativeTtsService_ListVoicesAndRpcRoundtripDoNotThrow()
    {
        var voices = WindowsNativeTtsService.ListVoices();
        Assert.NotNull(voices);

        string repo = Path.Combine(_tempRoot, "tts-rpc-repo");
        Directory.CreateDirectory(repo);
        string pipeName = $"AxionBox-Rpc-TtsTest-{Guid.NewGuid():N}";
        using var server = new AxionBoxRpcServer(repo, pipeName);

        var (c1, r1) = ToolboxRpcClient.TryCall(repo, "tts-voices", timeoutMs: 1000, pipeNameOverride: pipeName);
        Assert.True(c1);
        Assert.NotNull(r1);
        using (var d1 = JsonDocument.Parse(r1!))
        {
            Assert.True(d1.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(JsonValueKind.Array, d1.RootElement.GetProperty("voices").ValueKind);
        }

        var (c2, r2) = ToolboxRpcClient.TryCall(repo, "tts-stop", timeoutMs: 1000, pipeNameOverride: pipeName);
        Assert.True(c2);
        Assert.NotNull(r2);
        using (var d2 = JsonDocument.Parse(r2!))
        {
            Assert.True(d2.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(d2.RootElement.GetProperty("stopped").GetBoolean());
        }
    }
}
