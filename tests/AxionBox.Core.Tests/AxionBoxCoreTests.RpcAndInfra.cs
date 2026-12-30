using System.Text.Json;
using AxionBox.Core.Ops;
using AxionBox.Core.Rgb;
using AxionBox.Core.SystemInfra;
using AxionBox.Core.Theme;
using Xunit;

namespace AxionBox.Core.Tests;

public sealed partial class AxionBoxCoreTests
{
    [Fact]
    public void AxionBoxRpcServer_DispatchesCoreCommandsAndRejectsInvalidPayloads()
    {
        string pipeName = $"AxionBox-Rpc-Test-{Guid.NewGuid():N}";
        Assert.Equal(
            AxionBoxRpcServer.GetDefaultPipeName(_tempRoot),
            AxionBoxRpcServer.GetDefaultPipeName(_tempRoot.ToUpperInvariant()));
        Assert.NotEqual(
            AxionBoxRpcServer.GetDefaultPipeName(_tempRoot),
            AxionBoxRpcServer.GetDefaultPipeName(Path.Combine(_tempRoot, "other")));

        using var server = new AxionBoxRpcServer(_tempRoot, pipeNameOverride: pipeName);

        static JsonDocument Call(string repoRoot, string pipe, object payload)
        {
            var (ok, json) = ToolboxRpcClient.TryCallPayload(repoRoot, payload, connectTimeoutMs: 1500, readTimeoutMs: 12000, pipeNameOverride: pipe);
            Assert.True(ok, $"RPC call failed on pipe {pipe}");
            Assert.False(string.IsNullOrWhiteSpace(json), $"RPC response was empty for payload: {JsonSerializer.Serialize(payload)}");
            return JsonDocument.Parse(json!);
        }

        // Wait briefly for listener thread to bind
        bool ready = false;
        for (int i = 0; i < 20; i++)
        {
            var (connected, _) = ToolboxRpcClient.TryCallPayload(_tempRoot, new { cmd = "ping" }, 150, 1000, pipeNameOverride: pipeName);
            if (connected) { ready = true; break; }
            Thread.Sleep(50);
        }
        Assert.True(ready, "Test RPC server did not become reachable in time.");

        using (var ping = Call(_tempRoot, pipeName, new { cmd = "ping" }))
        {
            Assert.True(ping.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("ImeHudWinUi", ping.RootElement.GetProperty("host").GetString());
        }

        using (var status = Call(_tempRoot, pipeName, new { cmd = "status" }))
        {
            Assert.True(status.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(status.RootElement.TryGetProperty("ahk", out _));
        }

        using (var scenes = Call(_tempRoot, pipeName, new { cmd = "scene-list" }))
            Assert.Equal("ok", scenes.RootElement.GetProperty("status").GetString());

        using (var badScene = Call(_tempRoot, pipeName, new { cmd = "scene-apply" }))
        {
            Assert.False(badScene.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("missing_scene", badScene.RootElement.GetProperty("error").GetString());
        }

        using (var rdp = Call(_tempRoot, pipeName, new { cmd = "rdp-list" }))
            Assert.True(rdp.RootElement.GetProperty("ok").GetBoolean());

        using (var doc = Call(_tempRoot, pipeName, new { cmd = "doctor" }))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt32());
            Assert.True(doc.RootElement.GetProperty("checks").GetArrayLength() >= 9);
        }

        using (var voices = Call(_tempRoot, pipeName, new { cmd = "tts-voices" }))
            Assert.True(voices.RootElement.GetProperty("ok").GetBoolean());

        using (var cache = Call(_tempRoot, pipeName, new { cmd = "tts-cache-stats" }))
            Assert.True(cache.RootElement.GetProperty("ok").GetBoolean());

        using (var unknown = Call(_tempRoot, pipeName, new { cmd = "no-such-cmd" }))
        {
            Assert.False(unknown.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("unknown_command", unknown.RootElement.GetProperty("error").GetString());
        }

        using var rawClient = new System.IO.Pipes.NamedPipeClientStream(".", pipeName, System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
        rawClient.Connect(1500);
        byte[] badBytes = System.Text.Encoding.UTF8.GetBytes("{not-valid-json\n");
        rawClient.Write(badBytes, 0, badBytes.Length);
        rawClient.Flush();
        using var reader = new StreamReader(rawClient, System.Text.Encoding.UTF8);
        string? rawResp = reader.ReadLine();
        Assert.False(string.IsNullOrWhiteSpace(rawResp));
        using (var badJson = JsonDocument.Parse(rawResp!))
            Assert.False(badJson.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void ToastService_InspectAumidHandlesSourcePortableAndMissingLayouts()
    {
        // Missing layout
        var missing = ToastService.InspectAumid(_tempRoot, checkHostRegistry: false);
        Assert.False(missing.LogoPresent);
        Assert.False(missing.TrayPresent);
        Assert.False(missing.IcoPresent);
        Assert.Contains("logo=missing", missing.Detail);

        // Source Assets layout
        string srcAssets = Path.Combine(_tempRoot, "tools", "ime-hud-winui", "Assets");
        Directory.CreateDirectory(srcAssets);
        File.WriteAllBytes(Path.Combine(srcAssets, "axionbox-logo.png"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(srcAssets, "axionbox-tray.png"), [5, 6, 7, 8]);
        File.WriteAllBytes(Path.Combine(srcAssets, "axionbox.ico"), [9, 10]);

        var srcStatus = ToastService.InspectAumid(_tempRoot, checkHostRegistry: false);
        Assert.True(srcStatus.LogoPresent);
        Assert.True(srcStatus.TrayPresent);
        Assert.True(srcStatus.IcoPresent);

        // Portable out\Assets layout (no source Assets dir)
        string portableRoot = Path.Combine(_tempRoot, "portable");
        string outAssets = Path.Combine(portableRoot, "tools", "ime-hud-winui", "out", "Assets");
        Directory.CreateDirectory(outAssets);
        File.WriteAllBytes(Path.Combine(outAssets, "axionbox-logo.png"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(outAssets, "axionbox-tray.png"), [4, 5, 6]);

        var portableStatus = ToastService.InspectAumid(portableRoot, checkHostRegistry: false);
        Assert.True(portableStatus.LogoPresent);
        Assert.True(portableStatus.TrayPresent);
        Assert.True(portableStatus.IcoPresent);

        // Doctor includes brand/brand-notifications check
        var report = AxionBoxDoctorService.Run(
            _tempRoot,
            probeRpc: false,
            programFilesOverride: Path.Combine(_tempRoot, "pf"),
            vaultPathOverride: Path.Combine(_tempRoot, "vault.dpapi"));
        var brandCheck = Assert.Single(report.Checks, c => c.Category == "brand" && c.Id == "brand-notifications");
        Assert.Equal("ok", brandCheck.Status);
    }

    [Fact]
    public void ClipboardImageService_WrapDibAsBmpComputesExactOffsets()
    {
        static byte[] MakeDib(int headerSize, int bitCount, int compression, int clrUsed, int pixelBytes)
        {
            byte[] dib = new byte[headerSize + pixelBytes];
            BitConverter.GetBytes(headerSize).CopyTo(dib, 0);
            BitConverter.GetBytes((ushort)bitCount).CopyTo(dib, 14);
            BitConverter.GetBytes(compression).CopyTo(dib, 16);
            BitConverter.GetBytes(clrUsed).CopyTo(dib, 32);
            return dib;
        }

        // 24-bit RGB
        byte[] bmp24 = ClipboardImageService.WrapDibAsBmp(MakeDib(40, 24, 0, 0, 12));
        Assert.Equal((byte)'B', bmp24[0]);
        Assert.Equal((byte)'M', bmp24[1]);
        Assert.Equal(bmp24.Length, BitConverter.ToInt32(bmp24, 2));
        Assert.Equal(14 + 40, BitConverter.ToInt32(bmp24, 10));

        // 8-bit paletted (explicit 16 colors -> 64 byte palette)
        byte[] bmp8 = ClipboardImageService.WrapDibAsBmp(MakeDib(40, 8, 0, 16, 20));
        Assert.Equal(14 + 40 + 64, BitConverter.ToInt32(bmp8, 10));

        // 32-bit BI_BITFIELDS with 40-byte BITMAPINFOHEADER (12 byte masks)
        byte[] bmpBf = ClipboardImageService.WrapDibAsBmp(MakeDib(40, 32, 3, 0, 16));
        Assert.Equal(14 + 40 + 12, BitConverter.ToInt32(bmpBf, 10));
    }

    [Fact]
    public void ShellExplorerService_RejectsMissingAndBlankPathsSafely()
    {
        Assert.False(ShellExplorerService.RevealInExplorer(""));
        Assert.False(ShellExplorerService.RevealInExplorer("   "));
        Assert.False(ShellExplorerService.RevealInExplorer(Path.Combine(_tempRoot, "does-not-exist.txt")));
        Assert.False(ShellExplorerService.OpenWithShell(""));
        Assert.False(ShellExplorerService.OpenWithShell(Path.Combine(_tempRoot, "does-not-exist.txt")));
    }

    [Fact]
    public void WindowsColorModeService_ReadsStateAndNoOpsWhenSwitchesDisabled()
    {
        var state = WindowsColorModeService.GetCurrentState();
        Assert.True(state.AppsUseLightTheme || !state.AppsUseLightTheme);
        bool changed = WindowsColorModeService.ApplyColorMode(ThemeMode.Dark, switchApps: false, switchSystem: false, forceBroadcast: false);
        Assert.False(changed);
    }

    [Fact]
    public void ThinkPadBacklightService_And_WgcScreenSampler_GuardInputsSafely()
    {
        Assert.False(ThinkPadBacklightService.SetLevel(-1));
        Assert.False(ThinkPadBacklightService.SetLevel(3));
        Assert.False(ThinkPadBacklightService.SetLevel(99));
        _ = ThinkPadBacklightService.IsAvailable();
        _ = ThinkPadBacklightService.GetLevel();

        _ = WgcScreenSampler.IsSupported();
    }
}
