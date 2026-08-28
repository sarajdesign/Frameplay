using System.Net.Http.Headers;
using System.Text.Json;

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
}
