using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using AxionBox.Core.Config;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace AxionBox.Core.SystemInfra;

public sealed record BrandAumidStatus(
    bool LogoPresent,
    bool TrayPresent,
    bool IcoPresent,
    bool RegistryConfigured,
    string? StagedIconPath,
    bool StagedHashMatches,
    string Detail);

/// <summary>
/// Native WinRT toast notifications (&lt;50ms, zero PowerShell cold-start, zero temp .ps1 runner files).
/// Uses the dedicated `AxionBox` AUMID instead of PowerShell's AUMID so Windows displays AxionBox's
/// own brand name and icon.
/// </summary>
public static class ToastService
{
    public const string DefaultAppId = "AxionBox";
    public const string DefaultTag = "axionbox";
    public const string DefaultGroup = "axionbox";

    private const string AumidRegistrySubKey = @"Software\Classes\AppUserModelId\" + DefaultAppId;
    private static int s_registered;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    public static bool TrySetProcessAppUserModelId(string appId = DefaultAppId)
    {
        try
        {
            return SetCurrentProcessExplicitAppUserModelID(appId) == 0;
        }
        catch
        {
            return false;
        }
    }

    public static string? EnsureAumidRegistered(string? iconSourcePath = null)
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string? stagedIconPath = !string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(localAppData, "axionbox", "axionbox-logo.png")
                : null;

            string? sourcePath = ResolveIconSourcePath(iconSourcePath);
            if (!string.IsNullOrWhiteSpace(sourcePath) && !string.IsNullOrWhiteSpace(stagedIconPath))
            {
                try
                {
                    string? stageDir = Path.GetDirectoryName(stagedIconPath);
                    if (!string.IsNullOrWhiteSpace(stageDir))
                        Directory.CreateDirectory(stageDir);

                    bool shouldCopy = !File.Exists(stagedIconPath);
                    if (!shouldCopy)
                    {
                        var srcInfo = new FileInfo(sourcePath);
                        var dstInfo = new FileInfo(stagedIconPath);
                        shouldCopy = srcInfo.Length != dstInfo.Length
                            || srcInfo.LastWriteTimeUtc != dstInfo.LastWriteTimeUtc;
                    }
                    if (shouldCopy)
                        File.Copy(sourcePath, stagedIconPath, overwrite: true);
                }
                catch
                {
                    // Concurrent readers or locked icon file must not break notifications.
                }
            }

            string? iconUri = !string.IsNullOrWhiteSpace(stagedIconPath) && File.Exists(stagedIconPath)
                ? stagedIconPath
                : (!string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath) ? sourcePath : null);

            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(AumidRegistrySubKey, writable: true);
            if (key != null)
            {
                key.SetValue("DisplayName", "AxionBox", RegistryValueKind.String);
                key.SetValue("IconBackgroundColor", "0", RegistryValueKind.String);
                if (!string.IsNullOrWhiteSpace(iconUri))
                    key.SetValue("IconUri", iconUri, RegistryValueKind.String);
            }

            return iconUri;
        }
        catch
        {
            return null;
        }
    }

    public static string BuildToastXml(string title, string message, bool silent = true)
    {
        string safeTitle = SecurityElement.Escape(title ?? string.Empty) ?? string.Empty;
        string safeMessage = SecurityElement.Escape(message ?? string.Empty) ?? string.Empty;
        string audioTag = silent ? "<audio silent=\"true\"/>" : "";
        return
            $"<toast duration=\"short\"><visual><binding template=\"ToastGeneric\">" +
            $"<text>{safeTitle}</text><text>{safeMessage}</text>" +
            $"</binding></visual>{audioTag}</toast>";
    }

    public static bool Show(
        string title,
        string message,
        bool silent = true,
        string? appId = null,
        string? tag = DefaultTag,
        string? group = DefaultGroup)
    {
        try
        {
            string resolvedAppId = string.IsNullOrWhiteSpace(appId) ? DefaultAppId : appId;
            if (string.Equals(resolvedAppId, DefaultAppId, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Exchange(ref s_registered, 1) == 0)
            {
                EnsureAumidRegistered();
            }

            var doc = new XmlDocument();
            doc.LoadXml(BuildToastXml(title, message, silent));
            var toast = new ToastNotification(doc);
            if (!string.IsNullOrEmpty(tag))
                toast.Tag = tag;
            if (!string.IsNullOrEmpty(group))
            {
                toast.Group = group;
                try
                {
                    ToastNotificationManager.History.RemoveGroup(group, resolvedAppId);
                }
                catch
                {
                    // Ignore history cleanup failures on restricted environments.
                }
            }

            var notifier = ToastNotificationManager.CreateToastNotifier(resolvedAppId);
            notifier.Show(toast);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static BrandAumidStatus InspectAumid(string repoRoot, bool checkHostRegistry = true)
    {
        string sourceAssetsDir = Path.Combine(repoRoot, "tools", "ime-hud-winui", "Assets");
        string outAssetsDir = Path.Combine(repoRoot, "tools", "ime-hud-winui", "out", "Assets");
        bool usingOutAssets = !Directory.Exists(sourceAssetsDir) && Directory.Exists(outAssetsDir);
        string assetsDir = usingOutAssets ? outAssetsDir : sourceAssetsDir;

        string logoPath = Path.Combine(assetsDir, "axionbox-logo.png");
        string trayPath = Path.Combine(assetsDir, "axionbox-tray.png");
        string icoPath = Path.Combine(sourceAssetsDir, "axionbox.ico");

        bool logoPresent = File.Exists(logoPath);
        bool trayPresent = File.Exists(trayPath);
        bool icoPresent = usingOutAssets || File.Exists(icoPath);

        bool registryConfigured = false;
        string? stagedIconPath = null;
        bool stagedHashMatches = false;
        var notes = new List<string>();

        if (!logoPresent) notes.Add("logo=missing");
        if (!trayPresent) notes.Add("tray=missing");
        if (!icoPresent) notes.Add("ico=missing");

        if (checkHostRegistry)
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(AumidRegistrySubKey, writable: false);
                string? displayName = key?.GetValue("DisplayName") as string;
                stagedIconPath = key?.GetValue("IconUri") as string;
                registryConfigured = string.Equals(displayName, "AxionBox", StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(stagedIconPath);
                notes.Add(registryConfigured ? "aumid=ok" : "aumid=unregistered");

                if (registryConfigured && logoPresent && !string.IsNullOrWhiteSpace(stagedIconPath) && File.Exists(stagedIconPath))
                {
                    stagedHashMatches = string.Equals(
                        ComputeFileSha256(logoPath),
                        ComputeFileSha256(stagedIconPath),
                        StringComparison.OrdinalIgnoreCase);
                    notes.Add(stagedHashMatches ? "hash=match" : "hash=stale");
                }
                else if (registryConfigured)
                {
                    notes.Add("staged=missing");
                }
            }
            catch
            {
                notes.Add("aumid=unreadable");
            }
        }
        else
        {
            notes.Add("aumid=skipped");
        }

        return new BrandAumidStatus(
            logoPresent,
            trayPresent,
            icoPresent,
            registryConfigured,
            stagedIconPath,
            stagedHashMatches,
            string.Join(", ", notes));
    }

    private static string ComputeFileSha256(string path)
    {
        using FileStream fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static string? ResolveIconSourcePath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return explicitPath;

        string baseAsset = Path.Combine(AppContext.BaseDirectory, "Assets", "axionbox-logo.png");
        if (File.Exists(baseAsset))
            return baseAsset;

        string? repoRoot = RepoLocator.FindRepositoryRoot();
        if (!string.IsNullOrWhiteSpace(repoRoot))
        {
            string repoAsset = Path.Combine(repoRoot, "tools", "ime-hud-winui", "Assets", "axionbox-logo.png");
            if (File.Exists(repoAsset))
                return repoAsset;
        }

        return null;
    }
}
