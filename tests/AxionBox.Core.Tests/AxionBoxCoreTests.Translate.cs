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
    public async Task TranslationEngine_DirectionIdentityAndDisabledGate()
    {
        string fakeRepo = Path.Combine(_tempRoot, "repo-tr");
        Directory.CreateDirectory(fakeRepo);
        var engine = new TranslationEngine(fakeRepo);

        var (s1, t1) = TranslationEngine.ResolveDirection("你好世界", "auto", "auto");
        Assert.Equal(("zh", "en"), (s1, t1));

        var (s2, t2) = TranslationEngine.ResolveDirection("Hello World", "auto", "auto");
        Assert.Equal(("en", "zh"), (s2, t2));

        var sameLang = await engine.TranslateAsync("Hello World", "en", "en");
        Assert.True(sameLang.Ok);
        Assert.Equal("identity", sameLang.Engine);
        Assert.Equal("Hello World", sameLang.Text);

        var digits = await engine.TranslateAsync("12345-67890");
        Assert.True(digits.Ok);
        Assert.Equal("identity", digits.Engine);
    }

    [Fact]
    public void TranslationHistoryService_OptInBoundedDeduplicatesAndExportsMarkdown()
    {
        string store = Path.Combine(_tempRoot, "trans-hist.json");
        Assert.False(TranslationHistoryService.IsEnabled(store));
        Assert.False(TranslationHistoryService.TryRecord("hello", "你好", store));

        TranslationHistoryService.SetEnabled(true, store);
        Assert.True(TranslationHistoryService.TryRecord("hello", "你好", store));
        Assert.True(TranslationHistoryService.TryRecord("hello", "你好", store));
        Assert.Single(TranslationHistoryService.Load(store).Entries);

        string exportDir = Path.Combine(_tempRoot, "md-export");
        string mdPath = TranslationHistoryService.ExportMarkdownFile("hello", "你好", exportDir);
        Assert.True(File.Exists(mdPath));
        string md = File.ReadAllText(mdPath);
        Assert.Contains("## 原文", md);
        Assert.Contains("hello", md);
        Assert.Contains("## 译文", md);
        Assert.Contains("你好", md);

        TranslationHistoryService.Clear(store);
        Assert.Empty(TranslationHistoryService.Load(store).Entries);
    }

    [Fact]
    public async Task TranslationEngine_RunPromptAndTestProviderFailClosedWhenUnconfigured()
    {
        string repo = Path.Combine(_tempRoot, "trans-probe-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        File.WriteAllText(Path.Combine(transDir, "config.toml"), "[openai]\nbase_url = \"\"\nmodel = \"translategemma\"\n");
        string vault = Path.Combine(_tempRoot, "empty.dpapi");

        var engine = new TranslationEngine(repo, vaultPathOverride: vault);
        var (okPrompt, msgPrompt) = await engine.RunPromptActionAsync("hello world", "polish");
        Assert.False(okPrompt);
        Assert.Contains("openai.base_url", msgPrompt);

        var (okAli, msgAli) = await engine.TestProviderAsync("aliyun");
        Assert.False(okAli);
        Assert.Contains("密钥", msgAli);
        Assert.Null(CredentialStore.ResolveSecret("tencent.secret_id", "TEMP", vault, allowEnvFallback: false));
    }

    [Fact]
    public async Task TranslationEngine_StrictlyHonorsFallbackFalseProjectIdAndEmptyChoices()
    {
        string repo = Path.Combine(_tempRoot, "trans-strict-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string vault = Path.Combine(_tempRoot, "trans-strict.dpapi");
        File.WriteAllText(Path.Combine(transDir, "config.toml"),
            "engine = \"tencent\"\nfallback_without_credentials = false\nfallback_on_auth_error = false\ntimeout_s = 2\n[tencent]\nproject_id = 42\n[openai]\nbase_url = \"http://127.0.0.1:9/v1\"\nmodel = \"test\"\n");

        int calls = 0;
        string lastBody = "";
        var handler = new StubHttpHandler(req =>
        {
            calls++;
            lastBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            if (req.RequestUri!.AbsoluteUri.Contains("chat/completions"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"choices\":[]}", Encoding.UTF8, "application/json") };
            if (req.RequestUri.AbsoluteUri.Contains("tmt.tencentcloudapi.com"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"Response\":{\"Error\":{\"Code\":\"AuthFailure.SignatureFailure\"}}}", Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[[[\"fallback\"]]]", Encoding.UTF8, "application/json") };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: vault);

        var missing = await engine.TranslateAsync("hello world", "en", "zh");
        Assert.False(missing.Ok);
        Assert.Equal("credentials_missing", missing.ErrorCode);
        Assert.Equal(0, calls);

        CredentialStore.SetSecret("tencent.secret_id", "id-test", vault);
        CredentialStore.SetSecret("tencent.secret_key", "key-test", vault);
        var authFail = await engine.TranslateAsync("hello world", "en", "zh");
        Assert.False(authFail.Ok);
        Assert.Equal("auth_failed", authFail.ErrorCode);
        Assert.Equal(1, calls);
        Assert.Contains("\"ProjectId\":42", lastBody);

        var (aiOk, aiMsg) = await engine.RunPromptActionAsync("hello world", "polish");
        Assert.False(aiOk);
        Assert.Contains("InvalidOperationException", aiMsg);
    }

    [Fact]
    public async Task TranslationEngine_StreamPromptActionHandlesSseAndCustomAiPrompts()
    {
        string repo = Path.Combine(_tempRoot, "trans-sse-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string vault = Path.Combine(_tempRoot, "trans-sse.dpapi");
        File.WriteAllText(Path.Combine(transDir, "config.toml"),
            "[openai]\nbase_url = \"http://127.0.0.1:9/v1\"\nmodel = \"test\"\n[ai_prompts]\nsql = \"生成 SQL | Convert request to SQL.\"\npolish = \"定制润色 | Custom polish prompt\"\n");

        string sentPayload = "";
        var handler = new StubHttpHandler(req =>
        {
            sentPayload = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"SELECT \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"1;\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: vault);

        var presets = engine.GetAiPromptPresets();
        Assert.Contains(presets, p => p.Id == "sql" && p.Label == "生成 SQL");
        Assert.Equal("定制润色", presets.Single(p => p.Id == "polish").Label);

        var deltas = new List<string>();
        var (ok, text) = await engine.StreamPromptActionAsync("one", "sql", d => deltas.Add(d));
        Assert.True(ok);
        Assert.Equal("SELECT 1;", text);
        Assert.Equal(["SELECT ", "SELECT 1;"], deltas);
        Assert.Contains("\"stream\":true", sentPayload);
        Assert.Contains("Convert request to SQL.", sentPayload);
    }

    [Fact]
    public async Task TranslationEngine_AuthCooldownSkipsPrimaryAndSetsFallbackFrom()
    {
        string repo = Path.Combine(_tempRoot, "trans-cooldown-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string vault = Path.Combine(_tempRoot, "trans-cooldown.dpapi");
        string cooldown = Path.Combine(_tempRoot, "trans-cooldown.json");
        File.WriteAllText(Path.Combine(transDir, "config.toml"),
            "engine = \"tencent\"\nfallback_without_credentials = true\nfallback_on_auth_error = true\ntimeout_s = 2\n");
        CredentialStore.SetSecret("tencent.secret_id", "cd-id", vault);
        CredentialStore.SetSecret("tencent.secret_key", "cd-key", vault);

        int tencentCalls = 0;
        int googleCalls = 0;
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.Contains("tmt.tencentcloudapi.com"))
            {
                tencentCalls++;
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"Response\":{\"Error\":{\"Code\":\"AuthFailure.SecretIdNotFound\"}}}", Encoding.UTF8, "application/json")
                };
            }
            googleCalls++;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("[[[\"你好世界\"]]]", Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: vault, cooldownPathOverride: cooldown);

        var r1 = await engine.TranslateAsync("first cooldown sample " + Guid.NewGuid().ToString("N")[..6], "en", "zh");
        Assert.True(r1.Ok);
        Assert.Equal("google_gtx", r1.Engine);
        Assert.Equal("tencent", r1.FallbackFrom);
        Assert.Equal((1, 1), (tencentCalls, googleCalls));

        var r2 = await engine.TranslateAsync("second cooldown sample " + Guid.NewGuid().ToString("N")[..6], "en", "zh");
        Assert.True(r2.Ok);
        Assert.Equal("google_gtx", r2.Engine);
        Assert.Equal("tencent", r2.FallbackFrom);
        Assert.Equal((1, 2), (tencentCalls, googleCalls));
    }

    [Fact]
    public void TranslationEngine_SplitIntoSegmentsSplitsLongParagraphsLosslessly()
    {
        string full = new string('A', 1200) + ". \n\n" + new string('B', 1100) + "\n\n" + new string('C', 2000);
        var segs = TranslationEngine.SplitIntoSegments(full, 1800);
        Assert.True(segs.Count >= 4);
        Assert.All(segs, s => Assert.True(s.Text.Length <= 1800));
        string rejoined = string.Concat(segs.Select(s => s.Text + s.Separator));
        Assert.Equal(full, rejoined);
    }

    [Fact]
    public async Task TranslationEngine_MultiSegmentProgressCheckpointAndResume()
    {
        string repo = Path.Combine(_tempRoot, "trans-resume-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string vault = Path.Combine(_tempRoot, "trans-resume.dpapi");
        string resumePath = Path.Combine(_tempRoot, "resume.json");
        string progressPath = Path.Combine(_tempRoot, "progress.txt");
        File.WriteAllText(Path.Combine(transDir, "config.toml"),
            "engine = \"google_gtx\"\nmax_chars = 10000\ntimeout_s = 2\n");

        string nonce = Guid.NewGuid().ToString("N")[..8];
        string segA = $"[{nonce}-SEG1] " + new string('A', 1200) + ".";
        string segB = $"[{nonce}-SEG2] " + new string('B', 1200) + ".";
        string full = segA + "\n\n" + segB;

        int callCount = 0;
        bool failSecond = true;
        var handler = new StubHttpHandler(req =>
        {
            callCount++;
            string q = Uri.UnescapeDataString(req.RequestUri!.Query);
            if (failSecond && q.Contains("BBBB"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError);
            string marker = q.Contains("AAAA") ? "译文A" : "译文B";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent($"[[[\"{marker}\"]]]", Encoding.UTF8, "application/json")
            };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: vault);

        var partial = await engine.TranslateWithProgressAsync(full, "en", "zh", resumePath, progressPath, "req-1");
        Assert.False(partial.Ok);
        Assert.True(partial.Partial);
        Assert.Equal(2, partial.TotalSegments);
        Assert.Equal(1, partial.CompletedSegments);
        Assert.Equal(1, partial.FailedSegments);
        Assert.True(File.Exists(resumePath));
        Assert.True(File.Exists(progressPath));
        Assert.Contains("status=progress", File.ReadAllText(progressPath));

        failSecond = false;
        int callsBeforeResume = callCount;
        var resumed = await engine.TranslateWithProgressAsync(full, "en", "zh", resumePath, progressPath, "req-2");
        Assert.True(resumed.Ok);
        Assert.Equal(1, resumed.ResumedSegments);
        Assert.Equal(1, callCount - callsBeforeResume);
        Assert.Contains("译文A", resumed.Text);
        Assert.Contains("译文B", resumed.Text);
        Assert.False(File.Exists(resumePath));
    }

    [Fact]
    public async Task TranslationEngine_AiPromptsEditorGlossaryAndVisionSse()
    {
        string repo = Path.Combine(_tempRoot, "ai-vision-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        string cfgPath = Path.Combine(transDir, "config.toml");
        File.WriteAllText(cfgPath, "[openai]\nbase_url = \"http://127.0.0.1:9/v1\"\nmodel = \"vision-test\"\n");
        File.WriteAllText(Path.Combine(transDir, "glossary.toml"), "axionbox = \"AxionBox 工具箱\"\n");

        TranslationEngine.SaveAiPromptPresets(repo, [
            new AiPromptPreset("sql", "生成 SQL", "Convert request into SQL."),
            new AiPromptPreset("rewrite", "重写", "Rewrite clearly.")
        ]);

        string capturedBody = "";
        var handler = new StubHttpHandler(req =>
        {
            capturedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
            string sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"图表显示 \"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"正常\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: Path.Combine(_tempRoot, "empty.dpapi"));

        var presets = engine.GetAiPromptPresets();
        Assert.Contains(presets, p => p.Id == "dictionary");
        Assert.Contains(presets, p => p.Id == "sql" && p.Label == "生成 SQL");

        var (gOk, _) = await engine.StreamPromptActionAsync("Check axionbox settings", "dictionary", _ => { });
        Assert.True(gOk);
        using (var bodyDoc = JsonDocument.Parse(capturedBody))
        {
            string sysContent = bodyDoc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString() ?? "";
            Assert.Contains("AxionBox 工具箱", sysContent);
        }

        var chunks = new List<string>();
        var (vOk, vText) = await engine.AnalyzeImageStreamAsync([0x89, 0x50, 0x4E, 0x47], "image/png", "解读", c => { chunks.Add(c); return Task.CompletedTask; });
        Assert.True(vOk);
        Assert.Equal("图表显示 正常", vText);
        Assert.Equal(["图表显示 ", "图表显示 正常"], chunks);
        Assert.Contains("image_url", capturedBody);

        var (bigOk, bigMsg) = await engine.AnalyzeImageStreamAsync(new byte[4 * 1024 * 1024 + 1], "image/png", "解读");
        Assert.False(bigOk);
        Assert.Contains("4 MB", bigMsg);

        TranslationEngine.ResetAiPromptPresets(repo);
        Assert.DoesNotContain(engine.GetAiPromptPresets(), p => p.Id == "sql");
    }

    [Fact]
    public void TranslationHistoryService_FavoritesEvictionSearchAndAnkiCsv()
    {
        string store = Path.Combine(_tempRoot, "trans-hist-v2.json");
        TranslationHistoryService.SetEnabled(true, store);
        Assert.True(TranslationHistoryService.TryRecord("keep, \"quoted\"\nword", "保留译文", store));
        string favId = TranslationHistoryService.Load(store).Entries[0].Id;
        Assert.True(TranslationHistoryService.ToggleFavorite(favId, store));

        for (int i = 0; i < TranslationHistoryService.MaxEntries + 5; i++)
            TranslationHistoryService.TryRecord($"src-{i}", $"res-{i}", store);

        var loaded = TranslationHistoryService.Load(store);
        Assert.Equal(TranslationHistoryService.MaxEntries, loaded.Entries.Count);
        Assert.Contains(loaded.Entries, e => e.Id == favId && e.Favorite);

        var favs = TranslationHistoryService.Search(favoritesOnly: true, storePath: store);
        Assert.Single(favs);
        var matched = TranslationHistoryService.Search("src-54", storePath: store);
        Assert.Single(matched);

        string md = TranslationHistoryService.ExportBatchMarkdown(favs);
        Assert.Contains("★ ", md);
        Assert.Contains("保留译文", md);

        string csv = TranslationHistoryService.ExportAnkiCsv(favs);
        Assert.StartsWith("\uFEFFSource,Translation,CreatedUtc,Favorite", csv);
        Assert.Contains("\"keep, \"\"quoted\"\"\nword\"", csv);

        Assert.True(TranslationHistoryService.DeleteEntry(favId, store));
        Assert.Empty(TranslationHistoryService.Search(favoritesOnly: true, storePath: store));
    }

    [Fact]
    public async Task TranslationEngine_WritesBoundedPrivacySafeRouteTraceFile()
    {
        string repo = Path.Combine(_tempRoot, "trace-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        File.WriteAllText(Path.Combine(transDir, "config.toml"), "engine = \"tencent\"\nfallback_without_credentials = true\n");

        var handler = new StubHttpHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("[[[\"你好\",\"hello\",null,null,10]],null,\"en\"]", Encoding.UTF8, "application/json")
            });
        using var http = new HttpClient(handler);
        var engine = new TranslationEngine(
            repo,
            httpClient: http,
            vaultPathOverride: Path.Combine(_tempRoot, "empty-trace.dpapi"),
            cachePathOverride: Path.Combine(_tempRoot, "trace-cache.json"));

        string tracePath = Path.Combine(_tempRoot, "route.trace");
        string progressPath = Path.Combine(_tempRoot, "output.txt");
        var outcome = await engine.TranslateWithProgressAsync(
            "secret hello text",
            "en",
            "zh",
            progressOutputFile: progressPath,
            requestId: "req_trace_1",
            traceFilePath: tracePath);

        Assert.True(outcome.Ok);
        Assert.Equal("google_gtx", outcome.Engine);
        Assert.True(File.Exists(tracePath));
        string trace = File.ReadAllText(tracePath, Encoding.UTF8);
        Assert.Contains("version=1", trace);
        Assert.Contains("request_id=req_trace_1", trace);
        Assert.Contains("route_tencent=0,0,0,1,0,credentials", trace);
        Assert.Matches(@"route_google_gtx=1,0,0,0,\d+,none", trace);
        Assert.DoesNotContain("secret hello text", trace);
        Assert.DoesNotContain("你好", trace);

        // Repeat call hits isolated cache and records cached=1 cleanly.
        string tracePath2 = Path.Combine(_tempRoot, "route-cached.trace");
        var cachedOutcome = await engine.TranslateWithProgressAsync(
            "secret hello text",
            "en",
            "zh",
            progressOutputFile: progressPath,
            requestId: "req_trace_cached",
            traceFilePath: tracePath2);
        Assert.True(cachedOutcome.Ok);
        Assert.True(cachedOutcome.Cached);
        string trace2 = File.ReadAllText(tracePath2, Encoding.UTF8);
        Assert.Contains("route_google_gtx=0,0,1,0,0,none", trace2);

        // Colliding traceFilePath == progressOutputFile must not overwrite progressOutputFile.
        File.WriteAllText(progressPath, "KEEP_ME");
        await engine.TranslateWithProgressAsync(
            "another text",
            "en",
            "zh",
            progressOutputFile: progressPath,
            requestId: "req_trace_2",
            traceFilePath: progressPath);
        Assert.Equal("KEEP_ME", File.ReadAllText(progressPath, Encoding.UTF8));
    }

    [Fact]
    public async Task TranslationEngine_StreamFollowUpSendsMultiTurnMessages()
    {
        string repo = Path.Combine(_tempRoot, "followup-repo");
        string transDir = Path.Combine(repo, "tools", "translate");
        Directory.CreateDirectory(transDir);
        File.WriteAllText(Path.Combine(transDir, "config.toml"),
            "engine = \"openai\"\n[openai]\nbase_url = \"http://localhost:11434/v1\"\nmodel = \"test\"\n");

        string capturedBody = "";
        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            capturedBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            string sse = "data: {\"choices\":[{\"delta\":{\"content\":\"简短\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"说明\"}}]}\n\ndata: [DONE]\n\n";
            var resp = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
            return resp;
        }));

        var engine = new TranslationEngine(repo, httpClient: http, vaultPathOverride: Path.Combine(_tempRoot, "empty.dpapi"));
        var deltas = new List<string>();
        var prior = new List<(string Role, string Content)>
        {
            ("user", "解释语法"),
            ("assistant", "这是问候语。")
        };
        var (ok, text) = await engine.StreamFollowUpAsync("Hello", "你好", "更正式一点", d => deltas.Add(d), priorTurns: prior);

        Assert.True(ok);
        Assert.Equal("简短说明", text);
        Assert.NotEmpty(deltas);
        using var doc = JsonDocument.Parse(capturedBody);
        var msgs = doc.RootElement.GetProperty("messages");
        Assert.Equal(6, msgs.GetArrayLength());
        Assert.Equal("system", msgs[0].GetProperty("role").GetString());
        Assert.Equal("user", msgs[1].GetProperty("role").GetString());
        Assert.Equal("Hello", msgs[1].GetProperty("content").GetString());
        Assert.Equal("assistant", msgs[2].GetProperty("role").GetString());
        Assert.Equal("你好", msgs[2].GetProperty("content").GetString());
        Assert.Equal("user", msgs[3].GetProperty("role").GetString());
        Assert.Equal("解释语法", msgs[3].GetProperty("content").GetString());
        Assert.Equal("assistant", msgs[4].GetProperty("role").GetString());
        Assert.Equal("这是问候语。", msgs[4].GetProperty("content").GetString());
        Assert.Equal("user", msgs[5].GetProperty("role").GetString());
        Assert.Equal("更正式一点", msgs[5].GetProperty("content").GetString());
    }

}
