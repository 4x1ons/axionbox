using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using AxionBox.Core.Config;

namespace AxionBox.Core.Tts;

/// <summary>
/// Zero-dependency native .NET 10 Edge Neural TTS WebSocket client with MCI MP3 playback
/// and instant cancellation. Mirrors the protocol used by `edge-tts` without requiring Python.
/// </summary>
public static class EdgeNeuralTtsClient
{
    public const string TrustedClientToken = "6A5AA1D4EAFF4E9FB37E23D68491D6F4";
    public const string SecMsGecVersion = "1-143.0.3650.75";
    public const string WssBaseUrl = "wss://speech.platform.bing.com/consumer/speech/synthesize/readaloud/edge/v1";
    public const string DefaultZhVoice = "zh-CN-XiaoxiaoNeural";
    public const string DefaultEnVoice = "en-US-JennyNeural";
    private const string Origin = "chrome-extension://jdiccldimpdaibmpdkjnbmckianbfold";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0";
    private const string MciAlias = "axionbox_edge_tts";
    private const int MaxAudioBytes = 8 * 1024 * 1024;
    private const long WinEpochSecondsOffset = 11644473600L;

    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern int mciSendStringW(string command, StringBuilder? buffer, int bufferSize, IntPtr hwndCallback);

    public static string ComputeSecMsGec(DateTimeOffset utcNow)
    {
        long unixSeconds = utcNow.ToUnixTimeSeconds();
        long winSeconds = unixSeconds + WinEpochSecondsOffset;
        winSeconds -= winSeconds % 300;
        long ticks = winSeconds * 10_000_000L;
        string raw = $"{ticks}{TrustedClientToken}";
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(raw)));
    }

    public static string BuildSpeechConfigFrame(DateTimeOffset utcNow)
    {
        string ts = utcNow.UtcDateTime.ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'",
            System.Globalization.CultureInfo.InvariantCulture);
        return $"X-Timestamp:{ts}\r\n"
            + "Content-Type:application/json; charset=utf-8\r\n"
            + "Path:speech.config\r\n\r\n"
            + "{\"context\":{\"synthesis\":{\"audio\":{\"metadataoptions\":{\"sentenceBoundaryEnabled\":\"false\",\"wordBoundaryEnabled\":\"false\"},\"outputFormat\":\"audio-24khz-48kbitrate-mono-mp3\"}}}}";
    }

    public static string BuildSsmlFrame(
        string requestId,
        string voice,
        string text,
        string rate,
        string pitch,
        string volume,
        DateTimeOffset utcNow)
    {
        string ts = utcNow.UtcDateTime.ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'",
            System.Globalization.CultureInfo.InvariantCulture);
        string safeVoice = SecurityElement.Escape(string.IsNullOrWhiteSpace(voice) ? DefaultEnVoice : voice.Trim()) ?? DefaultEnVoice;
        string safeText = SecurityElement.Escape(text ?? "") ?? "";
        string safeRate = string.IsNullOrWhiteSpace(rate) ? "+0%" : rate.Trim();
        string safePitch = string.IsNullOrWhiteSpace(pitch) ? "+0Hz" : pitch.Trim();
        string safeVolume = string.IsNullOrWhiteSpace(volume) ? "+0%" : volume.Trim();
        string ssml = $"<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='en-US'>"
            + $"<voice name='{safeVoice}'>"
            + $"<prosody pitch='{SecurityElement.Escape(safePitch)}' rate='{SecurityElement.Escape(safeRate)}' volume='{SecurityElement.Escape(safeVolume)}'>"
            + $"{safeText}</prosody></voice></speak>";

        return $"X-RequestId:{requestId}\r\n"
            + "Content-Type:application/ssml+xml\r\n"
            + $"X-Timestamp:{ts}Z\r\n"
            + "Path:ssml\r\n\r\n"
            + ssml;
    }

    public static ReadOnlySpan<byte> ExtractAudioChunk(ReadOnlySpan<byte> binaryFrame)
    {
        if (binaryFrame.Length < 2)
            return ReadOnlySpan<byte>.Empty;
        int headerLength = BinaryPrimitives.ReadUInt16BigEndian(binaryFrame[..2]);
        int payloadOffset = 2 + headerLength;
        if (headerLength <= 0 || payloadOffset > binaryFrame.Length)
            return ReadOnlySpan<byte>.Empty;
        string header = Encoding.UTF8.GetString(binaryFrame.Slice(2, headerLength));
        bool isExactAudio = false;
        foreach (string line in header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Trim().Equals("Path:audio", StringComparison.OrdinalIgnoreCase))
            {
                isExactAudio = true;
                break;
            }
        }
        if (!isExactAudio)
            return ReadOnlySpan<byte>.Empty;
        return binaryFrame[payloadOffset..];
    }

    public static async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        int maxAttempts,
        TimeSpan attemptTimeout,
        TimeSpan retryDelay,
        CancellationToken ct)
    {
        int attempts = Math.Max(1, maxAttempts);
        Exception? lastError = null;
        for (int attempt = 1; attempt <= attempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(attemptTimeout);
            try
            {
                return await operation(attemptCts.Token);
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < attempts)
            {
                lastError = ex;
                if (retryDelay > TimeSpan.Zero)
                    await Task.Delay(retryDelay, ct);
            }
            catch (Exception ex)
            {
                lastError = ex;
                break;
            }
        }
        throw lastError ?? new InvalidOperationException("edge_tts_retry_exhausted");
    }

    public static Task<byte[]> SynthesizeMp3Async(
        string text,
        string voice,
        string rate,
        string pitch,
        string volume,
        CancellationToken ct = default) =>
        ExecuteWithRetryAsync(
            token => SynthesizeMp3OnceAsync(text, voice, rate, pitch, volume, token),
            maxAttempts: 2,
            attemptTimeout: TimeSpan.FromSeconds(15),
            retryDelay: TimeSpan.FromMilliseconds(350),
            ct);

    private static async Task<byte[]> SynthesizeMp3OnceAsync(
        string text,
        string voice,
        string rate,
        string pitch,
        string volume,
        CancellationToken ct)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        string connectionId = Guid.NewGuid().ToString("N");
        string requestId = Guid.NewGuid().ToString("N");
        string secMsGec = ComputeSecMsGec(now);
        var uri = new Uri(
            $"{WssBaseUrl}?TrustedClientToken={TrustedClientToken}&Sec-MS-GEC={secMsGec}&Sec-MS-GEC-Version={SecMsGecVersion}&ConnectionId={connectionId}");

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", Origin);
        ws.Options.SetRequestHeader("User-Agent", UserAgent);
        await ws.ConnectAsync(uri, ct);

        byte[] cfgBytes = Encoding.UTF8.GetBytes(BuildSpeechConfigFrame(now));
        await ws.SendAsync(cfgBytes, WebSocketMessageType.Text, endOfMessage: true, ct);

        byte[] ssmlBytes = Encoding.UTF8.GetBytes(BuildSsmlFrame(requestId, voice, text, rate, pitch, volume, now));
        await ws.SendAsync(ssmlBytes, WebSocketMessageType.Text, endOfMessage: true, ct);

        using var audio = new MemoryStream();
        using var msgBuf = new MemoryStream();
        byte[] recv = new byte[16 * 1024];

        while (ws.State == WebSocketState.Open)
        {
            msgBuf.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(recv, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    return audio.ToArray();
                msgBuf.Write(recv, 0, result.Count);
                if (msgBuf.Length > MaxAudioBytes)
                    throw new InvalidDataException("edge_tts_frame_too_large");
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text)
            {
                string meta = Encoding.UTF8.GetString(msgBuf.GetBuffer(), 0, (int)msgBuf.Length);
                if (meta.Contains("Path:turn.end", StringComparison.OrdinalIgnoreCase))
                    break;
            }
            else if (result.MessageType == WebSocketMessageType.Binary)
            {
                var chunk = ExtractAudioChunk(msgBuf.GetBuffer().AsSpan(0, (int)msgBuf.Length));
                if (!chunk.IsEmpty)
                {
                    if (audio.Length + chunk.Length > MaxAudioBytes)
                        throw new InvalidDataException("edge_tts_audio_too_large");
                    audio.Write(chunk);
                }
            }
        }

        return audio.ToArray();
    }

    public static void StopMp3Playback()
    {
        try
        {
            mciSendStringW($"stop {MciAlias}", null, 0, IntPtr.Zero);
            mciSendStringW($"close {MciAlias}", null, 0, IntPtr.Zero);
        }
        catch { }
    }

    public static void PlayMp3Sync(byte[] mp3Bytes, CancellationToken ct)
    {
        if (mp3Bytes.Length == 0) return;
        string dir = Path.Combine(RepoLocator.GetLocalAppDataRoot(), "tts-cache");
        Directory.CreateDirectory(dir);
        string tmpFile = Path.Combine(dir, $".edge-native-{Environment.ProcessId}-{Guid.NewGuid():N}.mp3");
        try
        {
            File.WriteAllBytes(tmpFile, mp3Bytes);
            StopMp3Playback();
            int openErr = mciSendStringW($"open \"{tmpFile}\" type mpegvideo alias {MciAlias}", null, 0, IntPtr.Zero);
            if (openErr != 0)
                throw new InvalidOperationException($"mci_open_failed_{openErr}");
            int playErr = mciSendStringW($"play {MciAlias}", null, 0, IntPtr.Zero);
            if (playErr != 0)
                throw new InvalidOperationException($"mci_play_failed_{playErr}");

            var status = new StringBuilder(64);
            while (!ct.IsCancellationRequested)
            {
                status.Clear();
                if (mciSendStringW($"status {MciAlias} mode", status, status.Capacity, IntPtr.Zero) != 0)
                    break;
                string mode = status.ToString().Trim();
                if (!mode.Equals("playing", StringComparison.OrdinalIgnoreCase)
                    && !mode.Equals("seeking", StringComparison.OrdinalIgnoreCase))
                    break;
                Thread.Sleep(40);
            }
        }
        finally
        {
            StopMp3Playback();
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }
}
