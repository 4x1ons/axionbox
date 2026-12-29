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

    [Fact]
    public void EdgeNeuralTtsClient_SecMsGecAndProtocolFramesAreWellFormed()
    {
        var t1 = new DateTimeOffset(2026, 12, 29, 8, 1, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 29, 8, 4, 59, TimeSpan.Zero);
        var t3 = new DateTimeOffset(2026, 12, 29, 8, 5, 0, TimeSpan.Zero);
        string g1 = EdgeNeuralTtsClient.ComputeSecMsGec(t1);
        string g2 = EdgeNeuralTtsClient.ComputeSecMsGec(t2);
        string g3 = EdgeNeuralTtsClient.ComputeSecMsGec(t3);

        Assert.Equal(64, g1.Length);
        Assert.Equal(g1, g2); // same 5-minute bucket
        Assert.NotEqual(g1, g3); // next 5-minute bucket

        string cfg = EdgeNeuralTtsClient.BuildSpeechConfigFrame(t1);
        Assert.Contains("Path:speech.config", cfg);
        Assert.Contains("audio-24khz-48kbitrate-mono-mp3", cfg);

        string ssml = EdgeNeuralTtsClient.BuildSsmlFrame("req1", "zh-CN-XiaoxiaoNeural", "A < B & C", "+10%", "+0Hz", "+0%", t1);
        Assert.Contains("X-RequestId:req1", ssml);
        Assert.Contains("Path:ssml", ssml);
        Assert.Contains("A &lt; B &amp; C", ssml);
        Assert.Contains("zh-CN-XiaoxiaoNeural", ssml);
    }

    [Fact]
    public void EdgeNeuralTtsClient_ExtractAudioChunkHandlesValidAndMalformedFrames()
    {
        byte[] header = System.Text.Encoding.UTF8.GetBytes("X-RequestId:1\r\nContent-Type:audio/mpeg\r\nPath:audio\r\n");
        byte[] audioPayload = [0xFF, 0xFB, 0x90, 0x64];
        byte[] frame = new byte[2 + header.Length + audioPayload.Length];
        frame[0] = (byte)(header.Length >> 8);
        frame[1] = (byte)(header.Length & 0xFF);
        header.CopyTo(frame, 2);
        audioPayload.CopyTo(frame, 2 + header.Length);

        var extracted = EdgeNeuralTtsClient.ExtractAudioChunk(frame);
        Assert.Equal(audioPayload, extracted.ToArray());

        // Non-audio header returns empty
        byte[] otherHeader = System.Text.Encoding.UTF8.GetBytes("Path:audio.metadata\r\n");
        byte[] otherFrame = new byte[2 + otherHeader.Length + 2];
        otherFrame[1] = (byte)otherHeader.Length;
        otherHeader.CopyTo(otherFrame, 2);
        Assert.True(EdgeNeuralTtsClient.ExtractAudioChunk(otherFrame).IsEmpty);

        // Truncated/malformed frames return empty
        Assert.True(EdgeNeuralTtsClient.ExtractAudioChunk([]).IsEmpty);
        Assert.True(EdgeNeuralTtsClient.ExtractAudioChunk([0x00]).IsEmpty);
        Assert.True(EdgeNeuralTtsClient.ExtractAudioChunk([0x10, 0x00, 0x41]).IsEmpty);
    }

    [Fact]
    public void WindowsNativeTtsService_ResolveEffectiveEngineHandlesWinrtEdgeAndAuto()
    {
        var voices = new List<TtsVoiceInfo>
        {
            new("id1", "Microsoft Yaoyao", "zh-CN", "Female")
        };
        Assert.Equal("winrt", WindowsNativeTtsService.ResolveEffectiveEngine("winrt", "zh-CN-XiaoxiaoNeural", voices));
        Assert.Equal("edge", WindowsNativeTtsService.ResolveEffectiveEngine("edge", "Microsoft Yaoyao", voices));
        Assert.Equal("winrt", WindowsNativeTtsService.ResolveEffectiveEngine("auto", "Microsoft Yaoyao", voices));
        Assert.Equal("edge", WindowsNativeTtsService.ResolveEffectiveEngine("auto", "en-US-JennyNeural", voices));
        Assert.Equal("edge", WindowsNativeTtsService.ResolveEffectiveEngine("auto", "Microsoft Yaoyao", []));
        Assert.Equal("sherpa", WindowsNativeTtsService.ResolveEffectiveEngine("sherpa", "Microsoft Yaoyao", voices));
    }

    [Fact]
    public void WindowsNativeTtsService_DiskCacheStoresRetrievesAndPrunesLru()
    {
        string cacheDir = Path.Combine(_tempRoot, "tts-lru-cache");
        string k1 = WindowsNativeTtsService.ComputeCacheKey("winrt", "Yaoyao", "+0%", "+0Hz", "+0%", "one");
        string k2 = WindowsNativeTtsService.ComputeCacheKey("winrt", "Yaoyao", "+0%", "+0Hz", "+0%", "two");
        string k3 = WindowsNativeTtsService.ComputeCacheKey("winrt", "Yaoyao", "+0%", "+0Hz", "+0%", "three");

        Assert.Null(WindowsNativeTtsService.TryReadAudioCache(cacheDir, k1, ".wav"));
        WindowsNativeTtsService.WriteAudioCache(cacheDir, k1, ".wav", [1, 2, 3], maxFiles: 2);
        File.SetLastWriteTimeUtc(Path.Combine(cacheDir, k1 + ".wav"), DateTime.UtcNow.AddMinutes(-10));
        WindowsNativeTtsService.WriteAudioCache(cacheDir, k2, ".wav", [4, 5, 6], maxFiles: 2);
        File.SetLastWriteTimeUtc(Path.Combine(cacheDir, k2 + ".wav"), DateTime.UtcNow.AddMinutes(-5));

        Assert.Equal(new byte[] { 1, 2, 3 }, WindowsNativeTtsService.TryReadAudioCache(cacheDir, k1, ".wav"));
        // k1 was just touched, so k2 is now the oldest entry and should be evicted when k3 is written.
        WindowsNativeTtsService.WriteAudioCache(cacheDir, k3, ".wav", [7, 8, 9], maxFiles: 2);

        Assert.NotNull(WindowsNativeTtsService.TryReadAudioCache(cacheDir, k1, ".wav"));
        Assert.NotNull(WindowsNativeTtsService.TryReadAudioCache(cacheDir, k3, ".wav"));
        Assert.Null(WindowsNativeTtsService.TryReadAudioCache(cacheDir, k2, ".wav"));
    }

    [Fact]
    public void WindowsNativeTtsService_CacheStatsAndClearWorkSafely()
    {
        string cacheDir = Path.Combine(_tempRoot, "tts-stats-cache");
        Directory.CreateDirectory(cacheDir);
        File.WriteAllBytes(Path.Combine(cacheDir, "a.wav"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(cacheDir, "b.mp3"), [5, 6]);
        File.WriteAllBytes(Path.Combine(cacheDir, "c.wav.tmp.1234"), [9, 9, 9]);
        File.WriteAllBytes(Path.Combine(cacheDir, "keep.txt"), [7, 8, 9]);

        var before = WindowsNativeTtsService.GetAudioCacheStats(cacheDir);
        Assert.Equal(2, before.FileCount);
        Assert.Equal(6L, before.TotalBytes);

        int deleted = WindowsNativeTtsService.ClearAudioCache(cacheDir);
        Assert.Equal(2, deleted);

        var after = WindowsNativeTtsService.GetAudioCacheStats(cacheDir);
        Assert.Equal(0, after.FileCount);
        Assert.Equal(0L, after.TotalBytes);
        Assert.True(File.Exists(Path.Combine(cacheDir, "keep.txt")));
        Assert.True(File.Exists(Path.Combine(cacheDir, "c.wav.tmp.1234")));
    }

    [Fact]
    public async Task EdgeNeuralTtsClient_ExecuteWithRetryRecoversTransientErrorAndRespectsCancellation()
    {
        // 1. Transient IOException recovers on attempt 2.
        int transientAttempts = 0;
        byte[] ok = await EdgeNeuralTtsClient.ExecuteWithRetryAsync(
            _ =>
            {
                transientAttempts++;
                if (transientAttempts == 1)
                    throw new IOException("transient");
                return Task.FromResult(new byte[] { 1, 2, 3 });
            },
            maxAttempts: 2,
            attemptTimeout: TimeSpan.FromSeconds(2),
            retryDelay: TimeSpan.FromMilliseconds(10),
            CancellationToken.None);
        Assert.Equal(2, transientAttempts);
        Assert.Equal(new byte[] { 1, 2, 3 }, ok);

        // 2. InvalidDataException is never retried.
        int invalidAttempts = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => EdgeNeuralTtsClient.ExecuteWithRetryAsync<int>(
            _ =>
            {
                invalidAttempts++;
                throw new InvalidDataException("bad_frame");
            },
            maxAttempts: 2,
            attemptTimeout: TimeSpan.FromSeconds(2),
            retryDelay: TimeSpan.FromMilliseconds(10),
            CancellationToken.None));
        Assert.Equal(1, invalidAttempts);

        // 3. Caller cancellation aborts immediately without retry.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int cancelAttempts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EdgeNeuralTtsClient.ExecuteWithRetryAsync<int>(
            _ =>
            {
                cancelAttempts++;
                return Task.FromResult(1);
            },
            maxAttempts: 2,
            attemptTimeout: TimeSpan.FromSeconds(2),
            retryDelay: TimeSpan.FromMilliseconds(10),
            cts.Token));
        Assert.Equal(0, cancelAttempts);

        // 4. Single-attempt timeout triggers retry and succeeds on attempt 2.
        int timeoutAttempts = 0;
        int recovered = await EdgeNeuralTtsClient.ExecuteWithRetryAsync(
            async token =>
            {
                timeoutAttempts++;
                if (timeoutAttempts == 1)
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                return 42;
            },
            maxAttempts: 2,
            attemptTimeout: TimeSpan.FromMilliseconds(80),
            retryDelay: TimeSpan.FromMilliseconds(10),
            CancellationToken.None);
        Assert.Equal(2, timeoutAttempts);
        Assert.Equal(42, recovered);
    }
}
