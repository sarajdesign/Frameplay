using System.Net.Http.Headers;
using System.Text.Json;
using Frameplay;

namespace Frameplay.Providers;

internal static class ProviderFactory
{
    private static readonly Dictionary<string, IVisionProvider> Providers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gemini"] = new GeminiProvider(),
        ["google"] = new GeminiProvider(),
        ["openai"] = new OpenAIProvider(),
        ["anthropic"] = new AnthropicProvider(),
        ["claude"] = new AnthropicProvider(),
        ["custom"] = new OpenAIProvider(),
        // legacy aliases kept for backward compat, not shown in TUI
        ["openai-compatible"] = new OpenAIProvider(),
        ["openrouter"] = new OpenAIProvider(),
        ["ollama"] = new OpenAIProvider(),
    };

    // Only these are shown in TUI
    public static readonly string[] DisplayProviders = ["gemini", "openai", "anthropic", "custom"];

    public static IVisionProvider Resolve(string? providerName, string model)
    {
        if (!string.IsNullOrWhiteSpace(providerName))
        {
            if (Providers.TryGetValue(providerName.Trim(), out var p)) return p;
            throw new ArgumentException($"Unknown provider '{providerName}'. Supported: {string.Join(", ", DisplayProviders)}");
        }

        var m = model.ToLowerInvariant();

        if (m.StartsWith("gemini") || m.StartsWith("google/") || m.Contains("gemini"))
            return Providers["gemini"];

        if (m.StartsWith("claude") || m.Contains("anthropic"))
            return Providers["anthropic"];

        if (m.StartsWith("gpt-") || m.StartsWith("o1") || m.StartsWith("o3") || m.StartsWith("chatgpt") ||
            m.Contains("gpt") || m.StartsWith("openai/"))
            return Providers["openai"];

        if (m.Contains("llava") || m.Contains("llama") || m.Contains("qwen") || m.Contains("mistral") || m.Contains("vision"))
            return Providers["openai"];

        if (m.Contains("/"))
            return Providers["openai"];

        if (m.StartsWith("gemini")) return Providers["gemini"];

        return Providers["openai"];
    }

    public static string? ResolveApiKey(IVisionProvider provider, string? explicitKey)
    {
        if (!string.IsNullOrWhiteSpace(explicitKey)) return explicitKey;

        foreach (var env in provider.SupportedEnvVars)
        {
            var v = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }

        foreach (var env in new[] { "API_KEY", "LLM_API_KEY", "VISION_API_KEY" })
        {
            var v = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }

        return null;
    }

    public static string ProviderHelp => """
        Providers: gemini (GEMINI_API_KEY), openai (OPENAI_API_KEY), anthropic (ANTHROPIC_API_KEY),
                   custom (any OpenAI-compatible via --base-url).
        Auto-detected from --model if --provider omitted.
        """;

    // Dynamic model listing + API check
    public static async Task<(bool ok, string msg, List<string>? models)> ValidateAndListModelsAsync(
        string providerName, string apiKey, string? baseUrl, CancellationToken ct = default)
    {
        var provider = Resolve(providerName, "test");
        var key = apiKey?.Trim();
        if (string.IsNullOrWhiteSpace(key)) return (false, "API key empty", null);

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            string url;
            HttpRequestMessage req;

            if (provider is GeminiProvider)
            {
                var basePrefix = string.IsNullOrWhiteSpace(baseUrl) ? "https://generativelanguage.googleapis.com" : baseUrl.TrimEnd('/');
                url = $"{basePrefix}/v1beta/models?key={Uri.EscapeDataString(key)}";
                req = new HttpRequestMessage(HttpMethod.Get, url);
            }
            else if (provider is AnthropicProvider)
            {
                var basePrefix = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.anthropic.com" : baseUrl.TrimEnd('/');
                url = basePrefix.Contains("/v1/") ? basePrefix : $"{basePrefix}/v1/models";
                // Anthropic models endpoint is not public for all keys; fallback to messages check with minimal body
                // Try models first, fallback to a cheap validation
                req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Add("x-api-key", key);
                req.Headers.Add("anthropic-version", "2023-06-01");
            }
            else // openai / custom
            {
                var basePrefix = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com" : baseUrl.TrimEnd('/');
                url = basePrefix.Contains("/v1/") ? basePrefix : $"{basePrefix}/v1/models";
                // handle openrouter/ollama baseUrl that already contains /v1
                if (url.EndsWith("/v1")) url += "/models";
                if (!url.Contains("/models")) url = url.TrimEnd('/') + "/models";
                req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }

            using var resp = await http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (!resp.IsSuccessStatusCode)
            {
                // Try to extract error message
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("error", out var err))
                    {
                        var msg = err.TryGetProperty("message", out var m) ? m.GetString() : err.ToString();
                        return (false, $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {msg}", null);
                    }
                }
                catch { }
                return (false, $"{(int)resp.StatusCode} {resp.ReasonPhrase}: {body[..Math.Min(300, body.Length)]}", null);
            }

            var models = new List<string>();
            using (var doc = JsonDocument.Parse(body))
            {
                var root = doc.RootElement;
                // OpenAI: {data:[{id:"gpt-4o"},...]}
                // Gemini: {models:[{name:"models/gemini-2.5-flash"},...]}
                // Anthropic: {data:[{id:"claude-3-5-sonnet..."},...]}
                if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                            models.Add(id.GetString()!);
                        else if (item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                            models.Add(name.GetString()!);
                    }
                }
                else if (root.TryGetProperty("models", out var gmodels) && gmodels.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in gmodels.EnumerateArray())
                    {
                        if (item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                        {
                            var n = name.GetString()!;
                            // Gemini returns "models/gemini-2.5-flash" -> strip prefix
                            models.Add(n.StartsWith("models/") ? n[7..] : n);
                        }
                    }
                }
            }

            if (models.Count == 0)
                return (true, "API key valid (no models listed)", null);

            // Filter to vision-capable-ish, but return all
            return (true, $"API key valid — {models.Count} models", models);
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null);
        }
    }

    // ── Probe each model with a tiny text ping ("Reply with exactly: ok") to see who actually replies ──
    // Text ping proves key/quota/model exists without vision quota.
    private static readonly byte[] ProbePngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAIAAAAlC+aJAAAApElEQVRoBdXBAQEAAAABIP6Pzg5V5FmRZ0WeFXlW5FmRZ0WeFXlW5FmRZ0WeFXlW5FmRZ0WeFXk25F2/gSDATbkAAAAASUVORK5CYII="); // 64x64 white opaque

    private static readonly IReadOnlyList<FrameData> ProbeFrames = new[] { new FrameData(0, ProbePngBytes) };

    public static string ProbeLogPath => Path.Combine(Path.GetTempPath(), "frameplay_probe.log");

    private static async Task<(bool ok, string detail)> ProbeSingleModelAsync(
        string providerName, string model, string apiKey, string? baseUrl, CancellationToken ct)
    {
        var provider = Resolve(providerName, model);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            // Text-only ping — proves key/quota/model exists without spending vision quota or requiring image handling.
            // Vision is verified at actual Run (7 PNGs). This keeps the health check quiet and fast.
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            string url;
            HttpRequestMessage req;

            if (provider is GeminiProvider)
            {
                var basePrefix = string.IsNullOrWhiteSpace(baseUrl) ? "https://generativelanguage.googleapis.com" : baseUrl.TrimEnd('/');
                url = $"{basePrefix}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
                var payload = new
                {
                    contents = new[] { new { role = "user", parts = new object[] { new { text = "Reply with exactly: ok" } } } },
                    generationConfig = new { temperature = 0.0, maxOutputTokens = 8 }
                };
                var json = JsonSerializer.Serialize(payload);
                req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
            }
            else if (provider is AnthropicProvider)
            {
                var basePrefix = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.anthropic.com" : baseUrl.TrimEnd('/');
                url = basePrefix.Contains("/v1/") ? basePrefix : $"{basePrefix}/v1/messages";
                var payload = new
                {
                    model = model,
                    max_tokens = 8,
                    messages = new[] { new { role = "user", content = new object[] { new { type = "text", text = "Reply with exactly: ok" } } } }
                };
                var json = JsonSerializer.Serialize(payload);
                req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
                req.Headers.Add("x-api-key", apiKey);
                req.Headers.Add("anthropic-version", "2023-06-01");
            }
            else
            {
                var basePrefix = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com" : baseUrl.TrimEnd('/');
                url = basePrefix.Contains("/v1/") || basePrefix.Contains("/chat/completions") ? basePrefix : $"{basePrefix}/v1/chat/completions";
                if (url.EndsWith("/v1")) url += "/chat/completions";
                var payload = new
                {
                    model = model,
                    max_tokens = 8,
                    temperature = 0.0,
                    messages = new object[]
                    {
                        new { role = "user", content = "Reply with exactly: ok" }
                    }
                };
                var json = JsonSerializer.Serialize(payload);
                req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            }

            using var resp = await http.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                string msg = $"{(int)resp.StatusCode} {resp.ReasonPhrase}";
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("error", out var err))
                    {
                        var m = err.TryGetProperty("message", out var mm) ? mm.GetString() : err.ToString();
                        if (!string.IsNullOrWhiteSpace(m)) msg += $": {m}";
                    }
                }
                catch { }
                if (msg.Length > 160) msg = msg[..160] + "…";
                return (false, msg);
            }
            // Any 200 with text counts as working — check for "ok" or any text
            bool hasText = body.Contains("ok", StringComparison.OrdinalIgnoreCase) || body.Contains("text", StringComparison.OrdinalIgnoreCase) || body.Length > 20;
            return (hasText, hasText ? "ok" : "200 but no text");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return (false, "timeout 12s");
        }
        catch (Exception ex)
        {
            var msg = ex.Message;
            if (msg.Length > 160) msg = msg[..160] + "…";
            return (false, msg);
        }
    }

    private static bool IsVisionModel(string id)
    {
        var lower = id.ToLowerInvariant();
        // Exclude non-vision / audio / embedding / transcribe / tts / veo / aqa
        if (lower.Contains("tts") || lower.Contains("native-audio") || lower.Contains("transcribe") ||
            lower.Contains("embedding") || lower.Contains("aqa") || lower.Contains("veo") ||
            lower.Contains("lyria") || lower.Contains("deep-research") || lower.Contains("robotics") ||
            lower.Contains("antigravity") || lower.Contains("gemma"))
            return false;
        // Vision models typically flash/pro/image
        return lower.Contains("flash") || lower.Contains("pro") || lower.Contains("image") || lower.Contains("gemini");
    }

    public static async Task<Dictionary<string, (bool ok, string detail)>> ProbeModelsAsync(
        string providerName, string apiKey, string? baseUrl, List<string> models, CancellationToken ct = default)
    {
        var results = new Dictionary<string, (bool ok, string detail)>(StringComparer.OrdinalIgnoreCase);
        // Text ping — just check key/quota, so take first 8 in list order (quiet, 1 parallel)
        var toProbe = models.Take(8).ToList();
        var semaphore = new SemaphoreSlim(1);
        foreach (var m in toProbe)
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var r = await ProbeSingleModelAsync(providerName, m, apiKey, baseUrl, ct);
                lock (results) results[m] = r;
                await Task.Delay(500, ct);
                try { File.AppendAllText(ProbeLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {providerName}/{m}: {(r.ok ? "✓" : "✗")} {r.detail}\n"); } catch { }
            }
            finally { semaphore.Release(); }
            if (ct.IsCancellationRequested) break;
        }
        // Mark un-probed as skipped
        foreach (var m in models.Where(m => !results.ContainsKey(m)))
            results[m] = (false, "skipped (>8 vision candidates — see probe log)");
        return results;
    }
}
