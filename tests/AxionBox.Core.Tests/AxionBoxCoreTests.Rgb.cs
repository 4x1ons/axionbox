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
    public void RgbAmbientMath_MatchesColorProcessingBlackFrameSnapAndConfigParsing()
    {
        string realRepo = RepoLocator.FindRepositoryRoot()!;
        var cfg = RgbConfig.Load(realRepo);
        Assert.Contains("b550", cfg.OpenRgbDeviceMatch);
        Assert.Equal(36, cfg.OpenRgbZoneSizes["d_led1"]);
        Assert.Equal(36, cfg.OpenRgbZoneSizes["d_led2"]);
        Assert.Equal(120, cfg.Hi75LedCount);

        // Black frame preserves prior EMA and emits null color.
        var priorEma = new RgbFloatColor(100, 120, 140);
        byte[] dark = new byte[100 * 3];
        var (darkEma, darkRgb, darkBr) = RgbAmbientMath.ProcessFrame(dark, 100, priorEma, 0.18, 22.0);
        Assert.Null(darkRgb);
        Assert.Equal(priorEma, darkEma);
        Assert.Equal(0.0, darkBr);

        // Bright frame snaps when delta >= snap_delta and smooths when delta < snap_delta.
        byte[] brightRed = new byte[100 * 3];
        for (int i = 0; i < 100; i++) { brightRed[i * 3] = 200; brightRed[i * 3 + 1] = 80; brightRed[i * 3 + 2] = 60; }
        var (snapEma, snapRgb, _) = RgbAmbientMath.ProcessFrame(brightRed, 100, priorEma, 0.18, 22.0, saturationBoost: 1.0, snapDelta: 50.0);
        Assert.NotNull(snapRgb);
        Assert.Equal(200, snapRgb!.Value.R);
        Assert.Equal(80, snapRgb.Value.G);
        Assert.Equal(60, snapRgb.Value.B);

        var (smoothEma, smoothRgb, _) = RgbAmbientMath.ProcessFrame(brightRed, 100, new RgbFloatColor(190, 80, 60), 0.2, 22.0, saturationBoost: 1.0, snapDelta: 80.0);
        Assert.NotNull(smoothRgb);
        Assert.Equal(192.0, smoothEma!.Value.R, precision: 6);
        Assert.NotNull(snapEma);
    }

    [Fact]
    public void Hi75HidDriver_BuildsExact520ByteInitAndDirectReports()
    {
        byte[] init = Hi75HidDriver.BuildInitReport();
        Assert.Equal(520, init.Length);
        Assert.Equal(0x06, init[0]);
        Assert.Equal(0x84, init[1]);
        Assert.Equal(0x01, init[4]);
        Assert.Equal(0x80, init[6]);
        Assert.Equal(0x00, init[8]);

        byte[] direct = Hi75HidDriver.BuildDirectReport(0x11, 0x22, 0x33, 120);
        Assert.Equal(520, direct.Length);
        Assert.Equal(0x06, direct[0]);
        Assert.Equal(0x08, direct[1]);
        Assert.Equal(0x01, direct[4]);
        Assert.Equal(0x7A, direct[6]);
        Assert.Equal(0x01, direct[7]);
        Assert.Equal(0x11, direct[8]);
        Assert.Equal(0x22, direct[9]);
        Assert.Equal(0x33, direct[10]);
        Assert.Equal(0x11, direct[8 + 119 * 3]);
        Assert.Equal(0x22, direct[8 + 119 * 3 + 1]);
        Assert.Equal(0x33, direct[8 + 119 * 3 + 2]);
        Assert.Equal(0x00, direct[8 + 120 * 3]);
    }

    [Fact]
    public async Task OpenRgbClient_LoopbackTcpHandshakeResizeAndUpdateLeds()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        bool sawDirectMode = false;
        int resizedZone = -1, resizedCount = -1;
        var ledPackets = new List<(ushort Count, byte R, byte G, byte B)>();

        static void WriteAscii(BinaryWriter bw, string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            bw.Write((ushort)(b.Length + 1));
            bw.Write(b);
            bw.Write((byte)0);
        }

        static byte[] BuildDevicePayload(uint zoneLeds)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write(0u); // size placeholder
            bw.Write(0);  // DeviceType.MOTHERBOARD
            WriteAscii(bw, "Gigabyte B550M DS3H");
            WriteAscii(bw, "Gigabyte");
            WriteAscii(bw, "desc");
            WriteAscii(bw, "1.0");
            WriteAscii(bw, "serial");
            WriteAscii(bw, "loc");
            bw.Write((ushort)2); // 2 modes
            bw.Write(0);         // active mode 0 (Static)
            foreach (string mName in new[] { "Static", "Direct" })
            {
                WriteAscii(bw, mName);
                bw.Write(0);  // value
                bw.Write(0u); // flags
                bw.Write(0u); bw.Write(0u); // speed min/max
                bw.Write(0u); bw.Write(0u); // brightness min/max (v3+)
                bw.Write(0u); bw.Write(0u); // colors min/max
                bw.Write(0u); // speed
                bw.Write(0u); // brightness (v3+)
                bw.Write(0u); // direction
                bw.Write(1u); // color_mode PER_LED
                bw.Write((ushort)0); // num_colors
            }
            bw.Write((ushort)1); // 1 zone
            WriteAscii(bw, "D_LED1");
            bw.Write(1);  // LINEAR
            bw.Write(0u); // leds_min
            bw.Write(100u); // leds_max
            bw.Write(zoneLeds);
            bw.Write((ushort)0); // matrix_zone_size
            bw.Write((ushort)0); // segments (v4+)
            bw.Write((ushort)zoneLeds); // leds
            for (uint i = 0; i < zoneLeds; i++) { WriteAscii(bw, $"LED {i}"); bw.Write(i); }
            bw.Write((ushort)zoneLeds); // colors
            for (uint i = 0; i < zoneLeds; i++) { bw.Write(0u); }
            bw.Flush();
            byte[] data = ms.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), (uint)data.Length);
            return data;
        }

        static void ReadAll(NetworkStream ns, byte[] buf)
        {
            int pos = 0;
            while (pos < buf.Length)
            {
                int n = ns.Read(buf, pos, buf.Length - pos);
                if (n <= 0) throw new EndOfStreamException();
                pos += n;
            }
        }

        var serverTask = Task.Run(() =>
        {
            using var client = listener.AcceptTcpClient();
            using var ns = client.GetStream();
            uint currentZoneLeds = 0;
            byte[] hdr = new byte[16];
            while (true)
            {
                try { ReadAll(ns, hdr); } catch (EndOfStreamException) { break; }
                uint devId = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4, 4));
                var pType = (OpenRgbPacketType)BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(8, 4));
                uint pSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(12, 4));
                byte[] body = pSize == 0 ? [] : new byte[pSize];
                if (pSize > 0) ReadAll(ns, body);

                switch (pType)
                {
                    case OpenRgbPacketType.RequestProtocolVersion:
                    {
                        byte[] resp = new byte[4];
                        BinaryPrimitives.WriteUInt32LittleEndian(resp, 4);
                        byte[] rh = OpenRgbClient.BuildHeader(0, pType, 4);
                        ns.Write(rh); ns.Write(resp); ns.Flush();
                        break;
                    }
                    case OpenRgbPacketType.RequestControllerCount:
                    {
                        byte[] resp = new byte[4];
                        BinaryPrimitives.WriteUInt32LittleEndian(resp, 1);
                        byte[] rh = OpenRgbClient.BuildHeader(0, pType, 4);
                        ns.Write(rh); ns.Write(resp); ns.Flush();
                        break;
                    }
                    case OpenRgbPacketType.RequestControllerData:
                    {
                        byte[] dev = BuildDevicePayload(currentZoneLeds);
                        byte[] rh = OpenRgbClient.BuildHeader(devId, pType, (uint)dev.Length);
                        ns.Write(rh); ns.Write(dev); ns.Flush();
                        break;
                    }
                    case OpenRgbPacketType.UpdateMode:
                    {
                        string text = Encoding.ASCII.GetString(body);
                        if (text.Contains("Direct", StringComparison.Ordinal)) sawDirectMode = true;
                        break;
                    }
                    case OpenRgbPacketType.ResizeZone:
                    {
                        resizedZone = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(0, 4));
                        resizedCount = BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(4, 4));
                        currentZoneLeds = (uint)resizedCount;
                        break;
                    }
                    case OpenRgbPacketType.UpdateLeds:
                    {
                        ushort cnt = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4, 2));
                        ledPackets.Add((cnt, body[6], body[7], body[8]));
                        break;
                    }
                }
            }
        });

        using (var ctrl = new OpenRgbController(
            enabled: true,
            host: "127.0.0.1",
            port: port,
            brightness: 100,
            mode: "Direct",
            deviceMatch: ["b550"],
            zoneSizes: new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["d_led1"] = 36 }))
        {
            Assert.True(ctrl.Push(new RgbByteColor(100, 150, 200)));
            Assert.True(ctrl.Off(force: true));
        }

        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sawDirectMode);
        Assert.Equal(0, resizedZone);
        Assert.Equal(36, resizedCount);
        Assert.Equal(2, ledPackets.Count);
        Assert.Equal((36, (byte)100, (byte)150, (byte)200), ledPackets[0]);
        Assert.Equal((36, (byte)0, (byte)0, (byte)0), ledPackets[1]);
    }

    [Fact]
    public void RgbAmbientService_QuitFlagToggleAndBench()
    {
        string flagName = RgbAmbientService.ComputeQuitFlagName(@"C:\Repo\tools\rgb");
        Assert.Matches("^rgb-quit-[0-9a-f]{24}\\.flag$", flagName);

        string stateDir = Path.Combine(_tempRoot, "rgb-state");
        Directory.CreateDirectory(stateDir);
        var (enabledAfterFirst, flagPath) = RgbAmbientService.ToggleLights(_tempRoot, stateDir);
        Assert.False(enabledAfterFirst);
        Assert.True(File.Exists(flagPath));
        var (enabledAfterSecond, _) = RgbAmbientService.ToggleLights(_tempRoot, stateDir);
        Assert.True(enabledAfterSecond);
        Assert.False(File.Exists(flagPath));

        string quitFile = Path.Combine(stateDir, flagName);
        long now = 1_700_000_000;
        File.WriteAllText(quitFile, JsonSerializer.Serialize(new
        {
            version = 1,
            id = "0123456789abcdef0123456789abcdef",
            expires_utc = now + 10,
            targets = new[] { new { pid = 4242, start_ticks = "123456789" } }
        }));
        Assert.True(RgbAmbientService.IsQuitRequested(quitFile, pidOverride: 4242, startTicksOverride: "123456789", nowUnixOverride: now));
        Assert.False(RgbAmbientService.IsQuitRequested(quitFile, pidOverride: 9999, startTicksOverride: "123456789", nowUnixOverride: now));
        Assert.False(RgbAmbientService.IsQuitRequested(quitFile, pidOverride: 4242, startTicksOverride: "123456789", nowUnixOverride: now + 31));
        File.WriteAllText(quitFile, "{bad json");
        Assert.False(RgbAmbientService.IsQuitRequested(quitFile, pidOverride: 4242, startTicksOverride: "123456789", nowUnixOverride: now));

        var bench = RgbAmbientService.RunBench(10);
        Assert.Equal(10, bench.Frames);
        Assert.True(bench.Fps > 0);
    }

    [Fact]
    public void RgbCaptureBackend_ConfigRegionAndStatusJson()
    {
        string cfgFile = Path.Combine(_tempRoot, "rgb-backend.toml");
        File.WriteAllText(cfgFile, "[capture]\nbackend = \"WGC\"\nregion = \"10,20,100,80\"\n");
        var wgcCfg = RgbConfig.LoadFromFile(cfgFile);
        Assert.Equal("wgc", wgcCfg.CaptureBackend);

        File.WriteAllText(cfgFile, "[capture]\n");
        var defaultCfg = RgbConfig.LoadFromFile(cfgFile);
        Assert.Equal("bitblt", defaultCfg.CaptureBackend);

        Assert.Equal((800, 450, 320, 180), ScreenSampler.ComputeRegion("", 1920, 1080));
        Assert.Equal((0, 0, 1920, 1080), ScreenSampler.ComputeRegion("full", 1920, 1080));
        Assert.Equal((10, 20, 100, 80), ScreenSampler.ComputeRegion("10,20,100,80", 1920, 1080));
        Assert.Equal((0, 0, 200, 100), ScreenSampler.ComputeRegion("", 200, 100));
        Assert.Equal((40, 10, 320, 180), ScreenSampler.ComputeRegion("bad", 400, 200));

        string realRepo = RepoLocator.FindRepositoryRoot()!;
        var svc = new RgbAmbientService(realRepo);
        using var statusDoc = JsonDocument.Parse(svc.GetStatusJson());
        Assert.Equal("bitblt", statusDoc.RootElement.GetProperty("captureBackend").GetString());
        Assert.True(statusDoc.RootElement.GetProperty("wgcSupported").ValueKind is JsonValueKind.True or JsonValueKind.False);
    }

    [Fact]
    public void RgbAmbientMath_AutoOffHonorsThresholdHoldAndRecovery()
    {
        string cfgPath = Path.Combine(_tempRoot, "rgb-auto-off.toml");
        File.WriteAllText(cfgPath, "[process]\nauto_off = true\noff_brightness = 3.5\noff_hold_s = 5.0\n");
        var cfg = RgbConfig.LoadFromFile(cfgPath);
        Assert.True(cfg.AutoOff);
        Assert.Equal(3.5, cfg.OffBrightness);
        Assert.Equal(5.0, cfg.OffHoldS);

        double? darkSince = null;
        // Disabled feature never triggers auto-off.
        Assert.False(RgbAmbientMath.ShouldAutoOff(false, 0.0, 3.5, 5.0, 10.0, ref darkSince));
        Assert.Null(darkSince);

        // Dark below hold duration keeps lights on while tracking start time.
        Assert.False(RgbAmbientMath.ShouldAutoOff(true, 2.0, 3.5, 5.0, 10.0, ref darkSince));
        Assert.Equal(10.0, darkSince);
        Assert.False(RgbAmbientMath.ShouldAutoOff(true, 3.5, 3.5, 5.0, 14.9, ref darkSince));
        Assert.True(RgbAmbientMath.ShouldAutoOff(true, 1.0, 3.5, 5.0, 15.0, ref darkSince));

        // Bright frame resets dark timer immediately.
        Assert.False(RgbAmbientMath.ShouldAutoOff(true, 10.0, 3.5, 5.0, 16.0, ref darkSince));
        Assert.Null(darkSince);
    }

    [Fact]
    public void RgbAmbientMath_PreservesDarkRichRedWhileFilteringDarkGrey()
    {
        byte[] darkRed = new byte[100 * 3];
        byte[] darkGrey = new byte[100 * 3];
        for (int i = 0; i < 100; i++)
        {
            darkRed[i * 3] = 56;
            darkRed[i * 3 + 1] = 4;
            darkRed[i * 3 + 2] = 4;

            darkGrey[i * 3] = 18;
            darkGrey[i * 3 + 1] = 18;
            darkGrey[i * 3 + 2] = 18;
        }

        var (redEma, redRgb, _) = RgbAmbientMath.ProcessFrame(darkRed, 100, null, 0.18, 22.0, saturationBoost: 1.0);
        Assert.NotNull(redRgb);
        Assert.True(redRgb!.Value.R > 50);
        Assert.True(redRgb.Value.G < 15);
        Assert.True(redRgb.Value.B < 15);

        var (greyEma, greyRgb, _) = RgbAmbientMath.ProcessFrame(darkGrey, 100, redEma, 0.18, 22.0, saturationBoost: 1.0);
        Assert.Null(greyRgb);
        Assert.Equal(redEma, greyEma);
    }

    [Fact]
    public void ScreenSampler_ComputeSampleGridBoundsFullScreen()
    {
        var (fullW, fullH) = ScreenSampler.ComputeSampleGrid(2560, 1440, 8);
        Assert.InRange(fullW, 1, 64);
        Assert.InRange(fullH, 1, 36);
        Assert.Equal((64, 36), (fullW, fullH));

        var (smallW, smallH) = ScreenSampler.ComputeSampleGrid(320, 180, 8);
        Assert.Equal((40, 23), (smallW, smallH));

        string cfgPath = Path.Combine(_tempRoot, "rgb-monitor.toml");
        File.WriteAllText(cfgPath, "[capture]\nmonitor = 2\nregion = \"full\"\n");
        var cfg = RgbConfig.LoadFromFile(cfgPath);
        Assert.Equal(2, cfg.CaptureMonitor);
        Assert.Equal("full", cfg.CaptureRegion);
    }

    [Fact]
    public void RgbAmbientMath_DominantModePicksRedOverMixedBlueWhileMeanBlendsPurple()
    {
        byte[] frame = new byte[100 * 3];
        for (int i = 0; i < 55; i++)
        {
            frame[i * 3] = 220;
            frame[i * 3 + 1] = 30;
            frame[i * 3 + 2] = 30;
        }
        for (int i = 55; i < 100; i++)
        {
            frame[i * 3] = 40;
            frame[i * 3 + 1] = 60;
            frame[i * 3 + 2] = 190;
        }

        var (_, domRgb, _) = RgbAmbientMath.ProcessFrame(frame, 100, null, 1.0, 22.0, saturationBoost: 1.0, colorMode: "dominant");
        var (_, meanRgb, _) = RgbAmbientMath.ProcessFrame(frame, 100, null, 1.0, 22.0, saturationBoost: 1.0, colorMode: "mean");

        Assert.NotNull(domRgb);
        Assert.NotNull(meanRgb);
        Assert.True(domRgb!.Value.R > 180, $"Expected dominant R > 180, got {domRgb.Value}");
        Assert.True(domRgb.Value.G < 50, $"Expected dominant G < 50, got {domRgb.Value}");
        Assert.True(domRgb.Value.B < 50, $"Expected dominant B < 50, got {domRgb.Value}");
        Assert.True(meanRgb!.Value.B > 90, $"Expected mean B > 90, got {meanRgb.Value}");
    }

    [Fact]
    public void RgbAmbientMath_DominantModeWrapsRedHueAcross360AndFallsBackForNeutral()
    {
        byte[] wrapRed = new byte[100 * 3];
        for (int i = 0; i < 50; i++)
        {
            wrapRed[i * 3] = 210;
            wrapRed[i * 3 + 1] = 20;
            wrapRed[i * 3 + 2] = 50; // ~345 deg
        }
        for (int i = 50; i < 100; i++)
        {
            wrapRed[i * 3] = 210;
            wrapRed[i * 3 + 1] = 50;
            wrapRed[i * 3 + 2] = 20; // ~15 deg
        }

        var (_, redRgb, _) = RgbAmbientMath.ProcessFrame(wrapRed, 100, null, 1.0, 22.0, saturationBoost: 1.0, colorMode: "dominant");
        Assert.NotNull(redRgb);
        Assert.True(redRgb!.Value.R > 190);
        Assert.True(redRgb.Value.G < 50);
        Assert.True(redRgb.Value.B < 50);

        byte[] grey = new byte[100 * 3];
        for (int i = 0; i < 100; i++)
        {
            grey[i * 3] = 160;
            grey[i * 3 + 1] = 160;
            grey[i * 3 + 2] = 160;
        }
        var (_, greyRgb, _) = RgbAmbientMath.ProcessFrame(grey, 100, null, 1.0, 22.0, saturationBoost: 1.0, colorMode: "dominant");
        Assert.NotNull(greyRgb);
        Assert.Equal(new RgbByteColor(160, 160, 160), greyRgb!.Value);
    }

    [Fact]
    public void RgbAmbientMath_AnalyzeFrameHistogramAndConfigColorMode()
    {
        byte[] frame = new byte[100 * 3];
        for (int i = 0; i < 50; i++) { frame[i * 3] = 220; frame[i * 3 + 1] = 20; frame[i * 3 + 2] = 20; }
        for (int i = 50; i < 80; i++) { frame[i * 3] = 20; frame[i * 3 + 1] = 50; frame[i * 3 + 2] = 210; }
        for (int i = 80; i < 100; i++) { frame[i * 3] = 5; frame[i * 3 + 1] = 5; frame[i * 3 + 2] = 5; }

        var hist = RgbAmbientMath.AnalyzeFrameHistogram(frame, 100, 22.0, 5);
        Assert.Equal(3, hist.Length);
        Assert.Equal("Red", hist[0].Name);
        Assert.Equal(50.0, hist[0].Pct);
        Assert.Equal([220, 20, 20], hist[0].AvgRgb);
        Assert.Equal("Blue", hist[1].Name);
        Assert.Equal(30.0, hist[1].Pct);
        Assert.Equal([20, 50, 210], hist[1].AvgRgb);
        Assert.Equal("Dark", hist[2].Name);
        Assert.Equal(20.0, hist[2].Pct);
        Assert.Equal([5, 5, 5], hist[2].AvgRgb);

        string meanPath = Path.Combine(_tempRoot, "rgb-mean.toml");
        File.WriteAllText(meanPath, "[process]\ncolor_mode = \"mean\"\n");
        Assert.Equal("mean", RgbConfig.LoadFromFile(meanPath).ColorMode);

        string missingPath = Path.Combine(_tempRoot, "rgb-default.toml");
        File.WriteAllText(missingPath, "[process]\nema_alpha = 0.2\n");
        Assert.Equal("dominant", RgbConfig.LoadFromFile(missingPath).ColorMode);

        string invalidPath = Path.Combine(_tempRoot, "rgb-invalid.toml");
        File.WriteAllText(invalidPath, "[process]\ncolor_mode = \"bogus\"\n");
        Assert.Equal("dominant", RgbConfig.LoadFromFile(invalidPath).ColorMode);
    }

    [Fact]
    public void RgbAmbientMath_BrightnessLiftAndLedGammaKeepRedPureWithoutPinkWashout()
    {
        byte[] red = new byte[100 * 3];
        byte[] darkRed = new byte[100 * 3];
        for (int i = 0; i < 100; i++)
        {
            red[i * 3] = 160; red[i * 3 + 1] = 25; red[i * 3 + 2] = 25;
            darkRed[i * 3] = 56; darkRed[i * 3 + 1] = 4; darkRed[i * 3 + 2] = 4;
        }

        var (_, pureRed, _) = RgbAmbientMath.ProcessFrame(
            red, 100, null, 1.0, 22.0, saturationBoost: 1.05, gamma: 0.80, colorMode: "dominant", brightnessLiftPeak: 210.0);
        Assert.NotNull(pureRed);
        Assert.Equal(210, pureRed!.Value.R);
        Assert.True(pureRed.Value.G < 30, $"Expected G < 30, got {pureRed.Value}");
        Assert.True(pureRed.Value.B < 30, $"Expected B < 30, got {pureRed.Value}");

        var (_, pinkRed, _) = RgbAmbientMath.ProcessFrame(
            red, 100, null, 1.0, 22.0, saturationBoost: 1.05, gamma: 1.4, colorMode: "dominant", brightnessLiftPeak: 0.0);
        Assert.NotNull(pinkRed);
        Assert.True(pinkRed!.Value.G > 40, $"Expected high-gamma pink washout G > 40, got {pinkRed.Value}");

        var (_, liftedDarkRed, _) = RgbAmbientMath.ProcessFrame(
            darkRed, 100, null, 1.0, 22.0, saturationBoost: 1.05, gamma: 0.80, colorMode: "dominant", brightnessLiftPeak: 210.0);
        Assert.NotNull(liftedDarkRed);
        Assert.True(liftedDarkRed!.Value.R >= 90, $"Expected lifted dark red R >= 90, got {liftedDarkRed.Value}");
        Assert.True(liftedDarkRed.Value.G <= 10, $"Expected lifted dark red G <= 10, got {liftedDarkRed.Value}");
        Assert.True(liftedDarkRed.Value.B <= 10, $"Expected lifted dark red B <= 10, got {liftedDarkRed.Value}");

        string customPath = Path.Combine(_tempRoot, "rgb-lift.toml");
        File.WriteAllText(customPath, "[process]\nbrightness_lift_peak = 190\n");
        Assert.Equal(190.0, RgbConfig.LoadFromFile(customPath).BrightnessLiftPeak);

        string defaultPath = Path.Combine(_tempRoot, "rgb-lift-default.toml");
        File.WriteAllText(defaultPath, "[process]\nema_alpha = 0.2\n");
        Assert.Equal(210.0, RgbConfig.LoadFromFile(defaultPath).BrightnessLiftPeak);
    }

    [Fact]
    public void RgbAmbientMath_ComputeAdaptiveFpsUsesActiveIdleAndDeepIdleTiers()
    {
        Assert.Equal(12, RgbAmbientMath.ComputeAdaptiveFps(idleForS: 0.5, idleTimeoutS: 3.0, fpsActive: 12, fpsIdle: 6));
        Assert.Equal(6, RgbAmbientMath.ComputeAdaptiveFps(idleForS: 4.0, idleTimeoutS: 3.0, fpsActive: 12, fpsIdle: 6));
        Assert.Equal(2, RgbAmbientMath.ComputeAdaptiveFps(idleForS: 10.5, idleTimeoutS: 3.0, fpsActive: 12, fpsIdle: 6));
        Assert.Equal(1, RgbAmbientMath.ComputeAdaptiveFps(idleForS: 12.0, idleTimeoutS: 3.0, fpsActive: 12, fpsIdle: 1));
    }

}
