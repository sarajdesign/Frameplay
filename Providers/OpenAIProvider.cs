using System.Text;
using System.Text.Json;

namespace Frameplay.Providers;

/// <summary>
/// OpenAI-compatible provider: covers OpenAI, Azure OpenAI, OpenRouter, Groq, Together, Ollama, etc.
/// Uses /v1/chat/completions with image_url parts.
/// </summary>
internal sealed class OpenAIProvider : IVisionProvider
{
    public string Name => "openai";
    public string[] SupportedEnvVars => ["OPENAI_API_KEY", "OPENAI_KEY", "API_KEY", "OPENROUTER_API_KEY", "GROQ_API_KEY"];

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public async Task<string> GenerateDirectorScriptAsync(
        IReadOnlyList<FrameData> frames,
        string model,
        string apiKey,
        string? baseUrl,
        CancellationToken ct = default)
    {
        if (frames.Count == 0)
            throw new ArgumentException("No frames extracted.", nameof(frames));

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };

        var basePrefix = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://api.openai.com"
            : baseUrl.TrimEnd('/');

        // Normalize: ensure we hit /v1/chat/completions
        var url = basePrefix.Contains("/v1/") || basePrefix.Contains("/chat/completions")
            ? basePrefix
            : $"{basePrefix}/v1/chat/completions";

        // Build user content as sequence of images + text
        var userContent = new List<object>(frames.Count + 1);
        foreach (var f in frames)
        {
            var isPng = f.Data.Length >= 4 && f.Data[0] == 0x89 && f.Data[1] == 0x50 && f.Data[2] == 0x4E && f.Data[3] == 0x47;
            var mime = isPng ? "image/png" : "image/jpeg";
            userContent.Add(new
            {
                type = "image_url",
                image_url = new
                {
                    url = $"data:{mime};base64,{Convert.ToBase64String(f.Data)}",
                    detail = "high"
                }
            });
        }
        userContent.Add(new
        {
            type = "text",
            text = Prompts.UserPrompt
        });

        var payload = new
        {
            model = model,
            temperature = 0.1,
            max_tokens = 4096,
            messages = new object[]
            {
                new { role = "system", content = Prompts.SystemPrompt },
                new { role = "user", content = userContent }
            }
        };

        var json = JsonSerializer.Serialize(payload, JsonOpts);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        Console.Error.WriteLine($"Dispatching context package to {model} via OpenAI-compatible ({frames.Count} frames)...");

        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"OpenAI API failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {body}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        // OpenAI shape: choices[0].message.content (string) OR choices[0].message.content is array
        if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var content))
            {
                if (content.ValueKind == JsonValueKind.String)
                {
                    var txt = content.GetString();
                    if (!string.IsNullOrEmpty(txt)) return txt;
                }
                else if (content.ValueKind == JsonValueKind.Array && content.GetArrayLength() > 0)
                {
                    // Some providers return array parts
                    var sb = new StringBuilder();
                    foreach (var part in content.EnumerateArray())
                    {
                        if (part.TryGetProperty("text", out var t)) sb.Append(t.GetString());
                        else if (part.ValueKind == JsonValueKind.String) sb.Append(part.GetString());
                    }
                    var txt = sb.ToString();
                    if (!string.IsNullOrEmpty(txt)) return txt;
                }
            }
            if (first.TryGetProperty("text", out var alt)) // legacy completions
            {
                var txt = alt.GetString();
                if (!string.IsNullOrEmpty(txt)) return txt;
            }
            throw new InvalidOperationException($"OpenAI returned no content. Full response: {body}");
        }

        if (root.TryGetProperty("error", out var err))
            throw new InvalidOperationException($"OpenAI error: {err}");

        throw new InvalidOperationException($"Unexpected OpenAI response shape: {body}");
    }

    public async Task<(string script, int promptTokens, int completionTokens)> GenerateDirectorScriptWithMetricsAsync(
        IReadOnlyList<FrameData> frames, string model, string apiKey, string? baseUrl, string? graphJson = null, CancellationToken ct = default)
    {
        if (frames.Count == 0) throw new ArgumentException("No frames extracted.", nameof(frames));
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var basePrefix = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.openai.com" : baseUrl.TrimEnd('/');
        var url = basePrefix.Contains("/v1/") || basePrefix.Contains("/chat/completions") ? basePrefix : $"{basePrefix}/v1/chat/completions";
        if (url.EndsWith("/v1")) url += "/chat/completions";
        var userContent = new List<object>(frames.Count + 2);
        if (!string.IsNullOrWhiteSpace(graphJson))
            userContent.Add(new { type = "text", text = $"Temporal Evidence Graph (TEG) 1.0.0 — authoritative timeline:\n```json\n{graphJson}\n```" });
        foreach (var f in frames)
        {
            var isPng = f.Data.Length >= 4 && f.Data[0] == 0x89 && f.Data[1] == 0x50 && f.Data[2] == 0x4E && f.Data[3] == 0x47;
            var mime = isPng ? "image/png" : "image/jpeg";
            userContent.Add(new { type = "image_url", image_url = new { url = $"data:{mime};base64,{Convert.ToBase64String(f.Data)}", detail = "high" } });
        }
        userContent.Add(new { type = "text", text = Prompts.UserPrompt });
        var payload = new { model = model, temperature = 0.1, max_tokens = 4096, messages = new object[] { new { role = "system", content = Prompts.SystemPrompt }, new { role = "user", content = userContent } } };
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        Console.Error.WriteLine($"Dispatching TEG+{frames.Count} frames to {model} via OpenAI-compatible (graph {(graphJson?.Length ?? 0)} chars)...");
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"OpenAI API failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {body}");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        int promptTokens = 0, completionTokens = 0;
        if (root.TryGetProperty("usage", out var usage))
        {
            if (usage.TryGetProperty("prompt_tokens", out var pt)) promptTokens = pt.GetInt32();
            if (usage.TryGetProperty("completion_tokens", out var ct2)) completionTokens = ct2.GetInt32();
            if (usage.TryGetProperty("total_tokens", out var tt) && promptTokens==0 && completionTokens==0) { promptTokens = tt.GetInt32()/2; completionTokens = tt.GetInt32()/2; }
        }
        string? text = null;
        if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msg) && msg.TryGetProperty("content", out var content))
            {
                if (content.ValueKind == JsonValueKind.String) text = content.GetString();
                else if (content.ValueKind == JsonValueKind.Array) { var sb = new StringBuilder(); foreach(var part in content.EnumerateArray()){ if(part.TryGetProperty("text", out var t)) sb.Append(t.GetString()); else if(part.ValueKind==JsonValueKind.String) sb.Append(part.GetString()); } text = sb.ToString(); }
            }
            if (string.IsNullOrEmpty(text) && first.TryGetProperty("text", out var alt)) text = alt.GetString();
        }
        if (string.IsNullOrEmpty(text)) throw new InvalidOperationException($"OpenAI returned no content. Full response: {body}");
        if (promptTokens==0) promptTokens = json.Length/4;
        if (completionTokens==0) completionTokens = text.Length/4;
        Console.Error.WriteLine($"Tokens: prompt {promptTokens} → completion {completionTokens} (total {promptTokens+completionTokens})");
        return (text, promptTokens, completionTokens);
    }
}

