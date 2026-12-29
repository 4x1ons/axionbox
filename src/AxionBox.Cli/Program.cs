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
using AxionBox.Core.Tts;

namespace AxionBox.Cli;

/// <summary>
/// Unified .NET 10 CLI replacing scattered PowerShell scripts for audio, theme, capture,
/// toast, clipboard image save, translate, native WinRT OCR, credentials, and watchdog.
/// </summary>
internal static partial class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        string repo = GetOption(args, "--repo") ?? RepoLocator.FindRepositoryRoot() ?? Environment.CurrentDirectory;
        string command = args[0].ToLowerInvariant();
        string[] sub = args.Skip(1).ToArray();

        try
        {
            return command switch
            {
                "audio" => HandleAudio(repo, sub),
                "theme" => await HandleThemeAsync(repo, sub),
                "capture" => await HandleCaptureAsync(repo, sub),
                "toast" => HandleToast(repo, sub),
                "clipboard-save-image" => await HandleClipboardSaveImageAsync(sub),
                "translate" => await HandleTranslateAsync(repo, sub),
                "tts" => await HandleTtsAsync(repo, sub),
                "ai-vision" => await HandleAiVisionAsync(repo, sub),
                "ocr-winrt" => await HandleOcrWinRtAsync(repo, sub),
                "ocr-tiered" => await HandleOcrTieredAsync(repo, sub),
                "credentials" => HandleCredentials(repo, sub),
                "scene" => HandleScene(repo, sub),
                "rdp" => HandleRdp(repo, sub),
                "rgb" => HandleRgb(repo, sub),
                "doctor" => HandleDoctor(repo, sub),
                "support-bundle" => HandleSupportBundle(repo, sub),
                "rpc-ping" => HandleRpcPing(repo),
                "watchdog" => new WatchdogService(repo).RunWatchdogCycle(),
                "start" => new WatchdogService(repo).StartAhk() ? 0 : 1,
                "status" => HandleStatus(repo),
                "reveal" => sub.Length > 0 && ShellExplorerService.RevealInExplorer(sub[0]) ? 0 : 1,
                "open" => sub.Length > 0 && ShellExplorerService.OpenWithShell(sub[0]) ? 0 : 1,
                _ => UnknownCommand(command)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR|{ex.GetType().Name}|{ex.Message}");
            return 1;
        }
    }


    private static string? GetOption(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: {cmd}");
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("axionbox-cli <audio|theme|capture|toast|clipboard-save-image|translate|tts|ai-vision|ocr-winrt|ocr-tiered|credentials|scene|rdp|rgb|doctor|support-bundle|rpc-ping|watchdog|start|status|reveal|open> [options]");
    }
}
