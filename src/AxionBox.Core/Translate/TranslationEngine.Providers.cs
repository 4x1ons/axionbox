using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AxionBox.Core.Config;
using AxionBox.Core.SystemInfra;

namespace AxionBox.Core.Translate;

public sealed partial class TranslationEngine
{
    public async Task<(bool Ok, string Text)> AnalyzeImageStreamAsync(
        byte[] imageBytes,
        string mimeType,
        string prompt,
        Func<string, Task>? onChunk = null,
        CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0)
            return (false, "图片内容为空。");
        if (imageBytes.Length > MaxVisionImageBytes)
            return (false, $"图片超出上限（最大 {MaxVisionImageBytes / (1024 * 1024)} MB）。");

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string baseUrl = cfg.GetString("openai.base_url", "").TrimEnd('/');
        string model = cfg.GetString("openai.vision_model", cfg.GetString("openai.model", "translategemma"));
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, "请先在「翻译设置 → 高级设置」中填写 OpenAI / Ollama 接口地址（openai.base_url）。");

        double timeoutSec = Math.Clamp(cfg.GetDouble("timeout_s", 4.0), 0.25, 30.0);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(60.0, timeoutSec * 6.0)));

        string safeMime = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType.Trim().ToLowerInvariant();
        string dataUrl = $"data:{safeMime};base64,{Convert.ToBase64String(imageBytes)}";
        string effectivePrompt = string.IsNullOrWhiteSpace(prompt)
            ? "请用简体中文简洁准确地解读这张截图的内容（如代码、公式、报错信息或图表要点）。"
            : prompt.Trim();
        bool wantsStream = onChunk != null;

        try
        {
            string? apiKey = ResolveSecret("openai.api_key", "OPENAI_API_KEY");
            string payload = JsonSerializer.Serialize(new
            {
                model,
                temperature = 0.2,
                stream = wantsStream,
                messages = new object[]
                {
                    new
                    {
                        role = "user",
                        content = new object[]
                        {
                            new { type = "text", text = effectivePrompt },
                            new { type = "image_url", image_url = new { url = dataUrl } }
                        }
                    }
                }
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            if (!wantsStream)
            {
                string body = await SendBoundedAsync(req, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                return (true, ExtractOpenAiContent(doc.RootElement));
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode is 401 or 403)
                    throw new AuthFailedException($"http_{(int)resp.StatusCode}");
                throw new HttpRequestException($"http_{(int)resp.StatusCode}");
            }

            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var sb = new StringBuilder();
                int bytesRead = 0;
                while (true)
                {
                    string? line = await reader.ReadLineAsync(reqCts.Token);
                    if (line == null) break;
                    bytesRead += Encoding.UTF8.GetByteCount(line) + 1;
                    if (bytesRead > MaxHttpResponseBytes)
                        throw new InvalidDataException("response_too_large");
                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                    string data = line[5..].Trim();
                    if (string.IsNullOrEmpty(data)) continue;
                    if (data == "[DONE]") break;
                    string? delta = TryExtractSseDelta(data);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sb.Append(delta);
                        await onChunk!(sb.ToString());
                    }
                }
                string finalText = sb.ToString().Trim();
                if (string.IsNullOrEmpty(finalText))
                    throw new InvalidOperationException("empty_choices");
                return (true, finalText);
            }
            else
            {
                string body = await ReadResponseContentBoundedAsync(resp, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                string content = ExtractOpenAiContent(doc.RootElement);
                await onChunk!(content);
                return (true, content);
            }
        }
        catch (AuthFailedException ex) { return (false, $"AI 鉴权失败（{ex.Message}），请检查 API Key。"); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return (false, "AI 视觉解读超时，请检查模型服务。"); }
        catch (Exception ex) { return (false, $"AI 视觉解读失败（{ex.GetType().Name}）"); }
    }


    public async Task<(bool Ok, string Message)> TestProviderAsync(string provider, CancellationToken ct = default)
    {
        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        double timeoutSec = Math.Clamp(cfg.GetDouble("timeout_s", 4.0), 0.25, 30.0);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(45.0, timeoutSec * 5.0)));
        string p = provider.Trim().ToLowerInvariant();
        try
        {
            string sample = p switch
            {
                "tencent" => await TranslateTencentAsync("hello", "en", "zh", cfg, reqCts.Token),
                "aliyun" => await TranslateAliyunAsync("hello", "en", "zh", cfg, reqCts.Token),
                "openai" or "llm" or "ollama" => await TranslateOpenAiCompatibleAsync("hello", "en", "zh", cfg, reqCts.Token),
                _ => throw new InvalidOperationException("unsupported_provider")
            };
            string preview = sample.Length > 24 ? sample[..24] + "…" : sample;
            return (true, $"连通正常（hello → {preview}）");
        }
        catch (MissingCredentialsException)
        {
            return (false, p == "openai" ? "未配置接口地址（请先在下方高级设置填写 openai.base_url）" : "尚未配置完整密钥");
        }
        catch (AuthFailedException ex)
        {
            return (false, $"鉴权失败（{ex.Message}），请检查密钥是否正确");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, "请求超时，请检查网络连接");
        }
        catch (Exception ex)
        {
            return (false, $"连通失败（{ex.GetType().Name}）");
        }
    }

    public Task<(bool Ok, string Text)> RunPromptActionAsync(string text, string action, CancellationToken ct = default) =>
        StreamPromptActionAsync(text, action, null, ct);

    public async Task<(bool Ok, string Text)> StreamPromptActionAsync(
        string text,
        string action,
        Action<string>? onDelta,
        CancellationToken ct = default)
    {
        string trimmed = text?.Trim() ?? "";
        if (string.IsNullOrEmpty(trimmed))
            return (false, "没有可处理的原文");

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string baseUrl = cfg.GetString("openai.base_url", "").TrimEnd('/');
        string model = cfg.GetString("openai.model", "translategemma");
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, "请先在「翻译设置 → 高级设置」中填写 OpenAI / Ollama 接口地址（openai.base_url）。");

        double timeoutSec = Math.Clamp(cfg.GetDouble("timeout_s", 4.0), 0.25, 30.0);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(45.0, timeoutSec * 5.0)));

        string actionId = action.Trim().ToLowerInvariant();
        var preset = GetAiPromptPresets(cfg).FirstOrDefault(p => string.Equals(p.Id, actionId, StringComparison.OrdinalIgnoreCase));
        string systemPrompt = (preset?.SystemPrompt ?? "Respond concisely in Simplified Chinese.") + BuildGlossaryHint(trimmed);
        bool wantsStream = onDelta != null;

        try
        {
            string? apiKey = ResolveSecret("openai.api_key", "OPENAI_API_KEY");
            string payload = JsonSerializer.Serialize(new
            {
                model,
                temperature = 0.2,
                stream = wantsStream,
                messages = new[]
                {
                    new { role = "system", content = systemPrompt },
                    new { role = "user", content = trimmed }
                }
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            if (!wantsStream)
            {
                string body = await SendBoundedAsync(req, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                return (true, ExtractOpenAiContent(doc.RootElement));
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode is 401 or 403)
                    throw new AuthFailedException($"http_{(int)resp.StatusCode}");
                throw new HttpRequestException($"http_{(int)resp.StatusCode}");
            }

            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var sb = new StringBuilder();
                int bytesRead = 0;
                while (true)
                {
                    string? line = await reader.ReadLineAsync(reqCts.Token);
                    if (line == null) break;
                    bytesRead += Encoding.UTF8.GetByteCount(line) + 1;
                    if (bytesRead > MaxHttpResponseBytes)
                        throw new InvalidDataException("response_too_large");

                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string data = line[5..].Trim();
                    if (string.IsNullOrEmpty(data)) continue;
                    if (data == "[DONE]") break;

                    string? delta = TryExtractSseDelta(data);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sb.Append(delta);
                        onDelta!(sb.ToString());
                    }
                }
                string finalText = sb.ToString().Trim();
                if (string.IsNullOrEmpty(finalText))
                    throw new InvalidOperationException("empty_choices");
                return (true, finalText);
            }
            else
            {
                string body = await ReadResponseContentBoundedAsync(resp, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                string content = ExtractOpenAiContent(doc.RootElement);
                onDelta!(content);
                return (true, content);
            }
        }
        catch (AuthFailedException ex)
        {
            return (false, $"AI 鉴权失败（{ex.Message}），请检查 OpenAI API Key。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, "AI 请求超时，请检查本地 Ollama 或接口连接。");
        }
        catch (Exception ex)
        {
            return (false, $"AI 请求失败（{ex.GetType().Name}）");
        }
    }

    public async Task<(bool Ok, string Text)> StreamFollowUpAsync(
        string sourceText,
        string previousResult,
        string followUpQuestion,
        Action<string>? onDelta,
        CancellationToken ct = default,
        IReadOnlyList<(string Role, string Content)>? priorTurns = null)
    {
        string question = followUpQuestion?.Trim() ?? "";
        if (string.IsNullOrEmpty(question))
            return (false, "请输入追问内容");

        var cfg = TomlDocumentStore.LoadFile(ConfigPath);
        string baseUrl = cfg.GetString("openai.base_url", "").TrimEnd('/');
        string model = cfg.GetString("openai.model", "translategemma");
        if (string.IsNullOrWhiteSpace(baseUrl))
            return (false, "请先在「翻译设置 → 高级设置」中填写 OpenAI / Ollama 接口地址（openai.base_url）。");

        double timeoutSec = Math.Clamp(cfg.GetDouble("timeout_s", 4.0), 0.25, 30.0);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(45.0, timeoutSec * 5.0)));

        string systemPrompt = "Respond concisely in Simplified Chinese as a helpful bilingual assistant." + BuildGlossaryHint(sourceText ?? "");
        bool wantsStream = onDelta != null;

        try
        {
            string? apiKey = ResolveSecret("openai.api_key", "OPENAI_API_KEY");
            var messages = new List<object>
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = sourceText ?? "" },
                new { role = "assistant", content = previousResult ?? "" }
            };
            if (priorTurns != null && priorTurns.Count > 0)
            {
                foreach (var (role, content) in priorTurns.TakeLast(6))
                {
                    if (role is "user" or "assistant" && !string.IsNullOrWhiteSpace(content))
                        messages.Add(new { role, content });
                }
            }
            messages.Add(new { role = "user", content = question });

            string payload = JsonSerializer.Serialize(new
            {
                model,
                temperature = 0.2,
                stream = wantsStream,
                messages
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
            req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            if (!wantsStream)
            {
                string body = await SendBoundedAsync(req, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                return (true, ExtractOpenAiContent(doc.RootElement));
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, reqCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode is 401 or 403)
                    throw new AuthFailedException($"http_{(int)resp.StatusCode}");
                throw new HttpRequestException($"http_{(int)resp.StatusCode}");
            }

            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(reqCts.Token);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var sb = new StringBuilder();
                int bytesRead = 0;
                while (true)
                {
                    string? line = await reader.ReadLineAsync(reqCts.Token);
                    if (line == null) break;
                    bytesRead += Encoding.UTF8.GetByteCount(line) + 1;
                    if (bytesRead > MaxHttpResponseBytes)
                        throw new InvalidDataException("response_too_large");

                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string data = line[5..].Trim();
                    if (string.IsNullOrEmpty(data)) continue;
                    if (data == "[DONE]") break;

                    string? delta = TryExtractSseDelta(data);
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sb.Append(delta);
                        onDelta!(sb.ToString());
                    }
                }
                string finalText = sb.ToString().Trim();
                if (string.IsNullOrEmpty(finalText))
                    throw new InvalidOperationException("empty_choices");
                return (true, finalText);
            }
            else
            {
                string body = await ReadResponseContentBoundedAsync(resp, reqCts.Token);
                using var doc = JsonDocument.Parse(body);
                string content = ExtractOpenAiContent(doc.RootElement);
                onDelta!(content);
                return (true, content);
            }
        }
        catch (AuthFailedException ex)
        {
            return (false, $"AI 鉴权失败（{ex.Message}），请检查 OpenAI API Key。");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, "AI 请求超时，请检查本地 Ollama 或接口连接。");
        }
        catch (Exception ex)
        {
            return (false, $"AI 请求失败（{ex.GetType().Name}）");
        }
    }

    private static string? TryExtractSseDelta(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                return null;
            var first = choices[0];
            if (first.TryGetProperty("delta", out var deltaEl) && deltaEl.ValueKind == JsonValueKind.Object
                && deltaEl.TryGetProperty("content", out var dc) && dc.ValueKind == JsonValueKind.String)
                return dc.GetString();
            if (first.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.Object
                && msgEl.TryGetProperty("content", out var mc) && mc.ValueKind == JsonValueKind.String)
                return mc.GetString();
        }
        catch { }
        return null;
    }


    private async Task<string> TranslateTencentAsync(string text, string src, string tgt, TomlDocumentStore.TomlDocument cfg, CancellationToken ct)
    {
        string? secretId = ResolveSecret("tencent.secret_id", "TENCENTCLOUD_SECRET_ID");
        string? secretKey = ResolveSecret("tencent.secret_key", "TENCENTCLOUD_SECRET_KEY");
        if (string.IsNullOrWhiteSpace(secretId) || string.IsNullOrWhiteSpace(secretKey))
            throw new MissingCredentialsException();

        string host = SanitizeHost(cfg.GetString("tencent.endpoint", "tmt.tencentcloudapi.com"));
        string region = cfg.GetString("tencent.region", "ap-shanghai");
        int projectId = Math.Max(0, cfg.GetInt("tencent.project_id", 0));
        string payload = JsonSerializer.Serialize(new
        {
            SourceText = text,
            Source = src,
            Target = tgt,
            ProjectId = projectId
        });

        DateTimeOffset now = DateTimeOffset.UtcNow;
        long timestamp = now.ToUnixTimeSeconds();
        string date = now.ToString("yyyy-MM-dd");
        string canonicalHeaders = $"content-type:application/json; charset=utf-8\nhost:{host}\nx-tc-action:texttranslate\n";
        string signedHeaders = "content-type;host;x-tc-action";
        string hashedPayload = Sha256Hex(payload);
        string canonicalRequest = $"POST\n/\n\n{canonicalHeaders}\n{signedHeaders}\n{hashedPayload}";

        string credentialScope = $"{date}/tmt/tc3_request";
        string stringToSign = $"TC3-HMAC-SHA256\n{timestamp}\n{credentialScope}\n{Sha256Hex(canonicalRequest)}";

        byte[] kDate = HmacSha256(Encoding.UTF8.GetBytes("TC3" + secretKey), date);
        byte[] kService = HmacSha256(kDate, "tmt");
        byte[] kSigning = HmacSha256(kService, "tc3_request");
        string signature = Convert.ToHexString(HmacSha256(kSigning, stringToSign)).ToLowerInvariant();

        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://{host}/");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        req.Headers.TryAddWithoutValidation("Authorization",
            $"TC3-HMAC-SHA256 Credential={secretId}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}");
        req.Headers.TryAddWithoutValidation("X-TC-Action", "TextTranslate");
        req.Headers.TryAddWithoutValidation("X-TC-Version", "2018-03-21");
        req.Headers.TryAddWithoutValidation("X-TC-Timestamp", timestamp.ToString());
        req.Headers.TryAddWithoutValidation("X-TC-Region", region);

        string body = await SendBoundedAsync(req, ct);
        using var doc = JsonDocument.Parse(body);
        JsonElement response = doc.RootElement.GetProperty("Response");
        if (response.TryGetProperty("Error", out var err))
        {
            string code = err.TryGetProperty("Code", out var c) ? c.GetString() ?? "" : "";
            if (code.Contains("AuthFailure", StringComparison.OrdinalIgnoreCase))
                throw new AuthFailedException(code);
            throw new InvalidOperationException("tencent_error:" + code);
        }
        return response.GetProperty("TargetText").GetString() ?? "";
    }

    private async Task<string> TranslateAliyunAsync(string text, string src, string tgt, TomlDocumentStore.TomlDocument cfg, CancellationToken ct)
    {
        string? accessKeyId = ResolveSecret("aliyun.access_key_id", "ALIBABA_CLOUD_ACCESS_KEY_ID")
            ?? ResolveSecret("aliyun.access_key_id", "ALIYUN_ACCESS_KEY_ID");
        string? accessKeySecret = ResolveSecret("aliyun.access_key_secret", "ALIBABA_CLOUD_ACCESS_KEY_SECRET")
            ?? ResolveSecret("aliyun.access_key_secret", "ALIYUN_ACCESS_KEY_SECRET");
        if (string.IsNullOrWhiteSpace(accessKeyId) || string.IsNullOrWhiteSpace(accessKeySecret))
            throw new MissingCredentialsException();

        string endpoint = SanitizeHost(cfg.GetString("aliyun.endpoint", "mt.cn-hangzhou.aliyuncs.com"));
        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["AccessKeyId"] = accessKeyId,
            ["Action"] = "TranslateGeneral",
            ["Format"] = "JSON",
            ["FormatType"] = "text",
            ["Scene"] = "general",
            ["SignatureMethod"] = "HMAC-SHA1",
            ["SignatureNonce"] = Guid.NewGuid().ToString("N"),
            ["SignatureVersion"] = "1.0",
            ["SourceLanguage"] = src,
            ["SourceText"] = text,
            ["TargetLanguage"] = tgt,
            ["Timestamp"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["Version"] = "2018-10-12"
        };

        string canonicalizedQuery = string.Join("&", parameters.Select(kv => $"{PercentEncode(kv.Key)}={PercentEncode(kv.Value)}"));
        string stringToSign = $"POST&%2F&{PercentEncode(canonicalizedQuery)}";
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(accessKeySecret + "&"));
        string signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));
        string formBody = $"{canonicalizedQuery}&Signature={PercentEncode(signature)}";

        using var req = new HttpRequestMessage(HttpMethod.Post, $"https://{endpoint}/");
        req.Content = new StringContent(formBody, Encoding.UTF8, "application/x-www-form-urlencoded");

        string body = await SendBoundedAsync(req, ct);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("Code", out var codeEl))
        {
            string codeStr = codeEl.ValueKind == JsonValueKind.String ? codeEl.GetString() ?? "" : codeEl.GetRawText();
            if (!string.IsNullOrEmpty(codeStr) && codeStr != "200")
            {
                if (codeStr.Contains("AccessKey", StringComparison.OrdinalIgnoreCase)
                    || codeStr.Contains("Signature", StringComparison.OrdinalIgnoreCase)
                    || codeStr.Contains("Auth", StringComparison.OrdinalIgnoreCase))
                    throw new AuthFailedException(codeStr);
                throw new InvalidOperationException("aliyun_error:" + codeStr);
            }
        }
        return root.GetProperty("Data").GetProperty("Translated").GetString() ?? "";
    }

    private static string PercentEncode(string value) =>
        Uri.EscapeDataString(value)
            .Replace("+", "%20")
            .Replace("*", "%2A")
            .Replace("%7E", "~");

    private async Task<string> TranslateGoogleGtxAsync(string text, string src, string tgt, CancellationToken ct)
    {
        if (Encoding.UTF8.GetByteCount(text) > 4000)
            throw new InvalidOperationException("too_long");

        string url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={Uri.EscapeDataString(src)}&tl={Uri.EscapeDataString(tgt)}&dt=t&q={Uri.EscapeDataString(text)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        string body = await SendBoundedAsync(req, ct);
        using var doc = JsonDocument.Parse(body);
        var sb = new StringBuilder();
        foreach (var segment in doc.RootElement[0].EnumerateArray())
        {
            if (segment.ValueKind == JsonValueKind.Array && segment.GetArrayLength() > 0 && segment[0].ValueKind == JsonValueKind.String)
                sb.Append(segment[0].GetString());
        }
        string result = sb.ToString().Trim();
        if (string.IsNullOrEmpty(result)) throw new InvalidOperationException("empty_response");
        return result;
    }

    private async Task<string> TranslateOpenAiCompatibleAsync(string text, string src, string tgt, TomlDocumentStore.TomlDocument cfg, CancellationToken ct)
    {
        string baseUrl = cfg.GetString("openai.base_url", "").TrimEnd('/');
        string model = cfg.GetString("openai.model", "translategemma");
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new MissingCredentialsException();

        string? apiKey = CredentialStore.ResolveSecret("openai.api_key", "OPENAI_API_KEY", _vaultPathOverride);
        string targetName = tgt == "zh" ? "Simplified Chinese" : "English";
        string sysPrompt = $"You are a precise translator. Translate the user text into {targetName}. Output ONLY the translation without explanation." + BuildGlossaryHint(text);
        string payload = JsonSerializer.Serialize(new
        {
            model,
            temperature = 0.1,
            messages = new[]
            {
                new { role = "system", content = sysPrompt },
                new { role = "user", content = text }
            }
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        string body = await SendBoundedAsync(req, ct);
        using var doc = JsonDocument.Parse(body);
        return ExtractOpenAiContent(doc.RootElement);
    }

    private static string SanitizeHost(string raw)
    {
        string h = raw.Trim();
        if (h.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) h = h[8..];
        else if (h.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) h = h[7..];
        return h.TrimEnd('/');
    }

    private static string ExtractOpenAiContent(JsonElement root)
    {
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("empty_choices");
        var first = choices[0];
        if (!first.TryGetProperty("message", out var msg) || msg.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("empty_choices");
        if (!msg.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("empty_choices");
        string content = contentEl.GetString()?.Trim() ?? "";
        if (string.IsNullOrEmpty(content))
            throw new InvalidOperationException("empty_choices");
        return content;
    }

    private async Task<string> SendBoundedAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var resp = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        string text = await ReadResponseContentBoundedAsync(resp, ct);
        if (!resp.IsSuccessStatusCode)
        {
            if ((int)resp.StatusCode is 401 or 403) throw new AuthFailedException($"http_{(int)resp.StatusCode}");
            throw new HttpRequestException($"http_{(int)resp.StatusCode}");
        }
        return text;
    }

    private static async Task<string> ReadResponseContentBoundedAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[16384];
        int total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > MaxHttpResponseBytes)
                throw new InvalidDataException("response_too_large");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

}
