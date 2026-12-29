using System.Text.Json;
using AxionBox.Core.Config;
using AxionBox.Core.Ops;

namespace AxionBox.ImeHudWinUi;

/// <summary>Fixed local helper, JSON stdio, no shell, keys, clipboard or network.</summary>
internal static class PreferencesBridge
{
    // Set only by the explicit isolated native test entry point.
    internal static string? ProbeTools;
    // Isolated tests can hold a successful write response to exercise later edits
    // deterministically. No requests, values or secrets are passed to the callback.
    internal static Func<Task>? ProbeAfterWrite;
    public static async Task<JsonElement> RunAsync(object? request, CancellationToken cancellation, bool defaults = false)
    {
        if (defaults && request != null) throw new ArgumentException("settings_unavailable");
        string repo = ResolveRepoRootOrThrow();
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? PreferencesBridgeService.GetSnapshotJson(repo, defaultsOnly: defaults)
                : PreferencesBridgeService.ApplyRequestJson(repo, request);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static async Task<JsonElement> RunConfigurationAsync(string module, object? request, CancellationToken cancellation)
    {
        if (module is not ("translate" or "tts" or "ocr" or "audio" or "theme" or "power" or "rgb" or "capture" or "raycast"))
            throw new ArgumentException("settings_unavailable");
        string repo = ResolveRepoRootOrThrow();
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? ConfigurationBridgeService.GetSnapshotJson(repo, module)
                : ConfigurationBridgeService.ApplyRequestJson(repo, module, request);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static async Task<JsonElement> RunControlsAsync(object? request, CancellationToken cancellation)
    {
        string repo = ResolveRepoRootOrThrow();
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? ControlsBridgeService.GetSnapshotJson(repo)
                : ControlsBridgeService.ApplyRequestJson(repo, request);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static async Task<JsonElement> RunCredentialsAsync(object? request, CancellationToken cancellation)
    {
        string repo = ResolveRepoRootOrThrow();
        string? vaultOverride = ProbeTools != null ? Path.Combine(repo, ".axionbox-state", "probe-credentials.dpapi") : null;
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? CredentialsBridgeService.GetSnapshotJson(repo, vaultOverride)
                : CredentialsBridgeService.ApplyRequestJson(repo, request, vaultOverride);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static async Task<JsonElement> RunReloadAsync(object? request, CancellationToken cancellation)
    {
        string repo = ResolveRepoRootOrThrow();
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string json = request == null
                ? ReloadCoordinatorService.GetSnapshotJson(repo)
                : ReloadCoordinatorService.ApplyRequestJson(repo, request);
            return ParseCloned(json);
        }, cancellation);
        if (request != null && ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static Task<JsonElement> RunStatusAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(StatusBridgeService.GetStatusJson(ResolveRepoRootOrThrow(), Environment.ProcessId));
        }, cancellation);

    public static Task<JsonElement> RunFullStatusAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(StatusBridgeService.GetFullDiagnosticsJson(ResolveRepoRootOrThrow(), Environment.ProcessId));
        }, cancellation);

    static string ResolveRepoRootOrThrow()
    {
        if (ProbeTools != null)
            return Path.GetDirectoryName(Path.GetFullPath(ProbeTools)) ?? throw new InvalidOperationException("settings_unavailable");
        return RepoLocator.FindRepositoryRoot() ?? throw new InvalidOperationException("settings_unavailable");
    }

    static JsonElement ParseCloned(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static Task<JsonElement> RunCaptureActivityAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(CaptureActivityService.GetSnapshotJson(ResolveRepoRootOrThrow()));
        }, cancellation);

    public static Task<JsonElement> RunCaptureRecentActionAsync(string mode, string action, CancellationToken cancellation)
    {
        if (mode is not ("Screenshot" or "Record") || action is not ("open" or "reveal" or "copy"))
            throw new ArgumentException("settings_unavailable");
        return Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(CaptureActivityService.ApplyActionJson(ResolveRepoRootOrThrow(), mode, action));
        }, cancellation);
    }

    public static Task<JsonElement> RunMaintenanceCenterAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(MaintenanceCenterService.GetSnapshotJson(ResolveRepoRootOrThrow()));
        }, cancellation);

    public static async Task<JsonElement> RequestMaintenanceCancelAsync(CancellationToken cancellation)
    {
        JsonElement result = await Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(MaintenanceCenterService.RequestCancelJson(ResolveRepoRootOrThrow()));
        }, cancellation);
        if (ProbeTools != null && ProbeAfterWrite is { } afterWrite)
            await afterWrite().WaitAsync(cancellation);
        return result;
    }

    public static Task<JsonElement> RunSearchCatalogAsync(CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            return ParseCloned(SettingsSearchCatalogService.GetCatalogJson());
        }, cancellation);

    public static Task<JsonElement> RunScenesAsync(object? request, CancellationToken cancellation) =>
        Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            string repo = ResolveRepoRootOrThrow();
            if (request == null)
                return ParseCloned(SceneProfileService.GetSnapshotJson(repo));

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(request));
            string action = doc.RootElement.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? "" : "";
            string json = action switch
            {
                "apply" => SceneProfileService.ApplySceneJson(repo, doc.RootElement.GetProperty("scene").GetString() ?? ""),
                "restore" => SceneProfileService.RestoreJson(repo),
                _ => throw new InvalidOperationException("invalid_request")
            };
            return ParseCloned(json);
        }, cancellation);

    internal static async Task VerifyIsolatedWritesAsync()
    {
        string repoRoot = RepoLocator.FindRepositoryRoot() ?? throw new InvalidOperationException("probe_repo_missing");
        string repo = Path.Combine(repoRoot, ".tmp", "settings-native-write-" + Guid.NewGuid().ToString("N"));
        string tools = Path.Combine(repo, "tools");
        Directory.CreateDirectory(tools);
        Directory.CreateDirectory(Path.Combine(repo, "ahk"));
        await File.WriteAllBytesAsync(
            Path.Combine(repo, "ahk", "shortcuts.ahk"),
            await File.ReadAllBytesAsync(Path.Combine(repoRoot, "ahk", "shortcuts.ahk")));
        foreach (string module in new[] { "translate", "tts", "theme-scheduler" })
        {
            Directory.CreateDirectory(Path.Combine(tools, module));
            await File.WriteAllTextAsync(Path.Combine(tools, module, "config.toml"), "# isolated probe; no credentials\n");
        }
        ProbeTools = tools;
        try
        {
            JsonElement initial = await RunControlsAsync(null, CancellationToken.None);
            JsonElement off = await RunControlsAsync(
                new { revision = initial.GetProperty("revision").GetString(), changes = new { module_theme_enabled = false } },
                CancellationToken.None);
            JsonElement read = await RunControlsAsync(null, CancellationToken.None);
            if (read.GetProperty("values").GetProperty("module_theme_enabled").GetBoolean())
                throw new InvalidOperationException("probe_switch_reverted");
            await RunControlsAsync(
                new { revision = off.GetProperty("revision").GetString(), changes = new { module_theme_enabled = true } },
                CancellationToken.None);

            JsonElement prefs = await RunAsync(null, CancellationToken.None);
            await RunAsync(
                new { revision = prefs.GetProperty("revision").GetString(), changes = new { translate = new { target_language = "en" } } },
                CancellationToken.None);
            if ((await RunAsync(null, CancellationToken.None)).GetProperty("values").GetProperty("translate").GetProperty("target_language").GetString() != "en")
                throw new InvalidOperationException("probe_preference_not_saved");

            JsonElement config = await RunConfigurationAsync("theme", null, CancellationToken.None);
            await RunConfigurationAsync(
                "theme",
                new { revision = config.GetProperty("revision").GetString(), changes = new Dictionary<string, object> { ["general.show_notification"] = true } },
                CancellationToken.None);
            if (!(await RunConfigurationAsync("theme", null, CancellationToken.None)).GetProperty("fields").EnumerateArray()
                .First(field => field.GetProperty("key").GetString() == "general.show_notification").GetProperty("value").GetBoolean())
                throw new InvalidOperationException("probe_config_not_saved");

            HudLog.Line("settings-write-probe=passed controls=off+on preferences=readback module=readback scope=isolated mode=native");
        }
        finally
        {
            ProbeTools = null;
            try { Directory.Delete(repo, recursive: true); } catch { }
        }
    }
}
