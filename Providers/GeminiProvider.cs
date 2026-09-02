using System.Text;
using System.Text.Json;

namespace Frameplay.Providers;

internal sealed class GeminiProvider : IVisionProvider
{
    public string Name => "gemini";
    public string[] SupportedEnvVars => ["GEMINI_API_KEY", "GOOGLE_API_KEY", "API_KEY"];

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

        // baseUrl override allows testing against fake endpoint; default is Generative Language API
        var basePrefix = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://generativelanguage.googleapis.com"
            : baseUrl.TrimEnd('/');

        var url = $"{basePrefix}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";

        var parts = new List<object>(frames.Count + 1);
        foreach (var f in frames)
        {
            // TEG keyframes are PNG (89 50 4E 47), legacy frames are JPEG (FF D8)
            var isPng = f.Data.Length >= 4 && f.Data[0] == 0x89 && f.Data[1] == 0x50 && f.Data[2] == 0x4E && f.Data[3] == 0x47;
            parts.Add(new
            {
                inline_data = new
                {
                    mime_type = isPng ? "image/png" : "image/jpeg",
                    data = Convert.ToBase64String(f.Data)
                }
            });
        }
        parts.Add(new { text = Prompts.UserPrompt });

        var payload = new
        {
            system_instruction = new
            {
                parts = new[] { new { text = Prompts.SystemPrompt } }
            },
            contents = new[]
            {
                new { role = "user", parts }
            },
            generationConfig = new
            {
                temperature = 0.1
            }
        };

        var json = JsonSerializer.Serialize(payload, JsonOpts);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

        Console.Error.WriteLine($"Dispatching context package to {model} via Gemini ({frames.Count} frames)...");

        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Gemini API failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {body}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (root.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0)
        {
            var first = candidates[0];
            if (first.TryGetProperty("content", out var content) &&
                content.TryGetProperty("parts", out var rparts) &&
                rparts.GetArrayLength() > 0)
            {
                var text = rparts[0].TryGetProperty("text", out var t) ? t.GetString() : null;
                if (!string.IsNullOrEmpty(text)) return text;
            }
            throw new InvalidOperationException($"Gemini returned no text. Full response: {body}");
        }

        if (root.TryGetProperty("error", out var err))
            throw new InvalidOperationException($"Gemini error: {err}");

        throw new InvalidOperationException($"Unexpected Gemini response shape: {body}");
    }

    public async Task<(string script, int promptTokens, int completionTokens)> GenerateDirectorScriptWithMetricsAsync(
        IReadOnlyList<FrameData> frames, string model, string apiKey, string? baseUrl, string? graphJson = null, CancellationToken ct = default)
    {
        if (frames.Count == 0) throw new ArgumentException("No frames extracted.", nameof(frames));
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var basePrefix = string.IsNullOrWhiteSpace(baseUrl) ? "https://generativelanguage.googleapis.com" : baseUrl.TrimEnd('/');
        var url = $"{basePrefix}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent?key={Uri.EscapeDataString(apiKey)}";
        var parts = new List<object>(frames.Count + 2);
        if (!string.IsNullOrWhiteSpace(graphJson))
        {
            parts.Add(new { text = $"Temporal Evidence Graph (TEG) 1.0.0 — authoritative timeline, cite evidence_refs:\n```json\n{graphJson}\n```" });
        }
        foreach (var f in frames)
        {
            var isPng = f.Data.Length >= 4 && f.Data[0] == 0x89 && f.Data[1] == 0x50 && f.Data[2] == 0x4E && f.Data[3] == 0x47;
            parts.Add(new { inline_data = new { mime_type = isPng ? "image/png" : "image/jpeg", data = Convert.ToBase64String(f.Data) } });
        }
        parts.Add(new { text = Prompts.UserPrompt });
        var payload = new
        {
            system_instruction = new { parts = new[] { new { text = Prompts.SystemPrompt } } },
            contents = new[] { new { role = "user", parts } },
            generationConfig = new { temperature = 0.1 }
        };
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        Console.Error.WriteLine($"Dispatching TEG+{frames.Count} frames to {model} via Gemini (graph {(graphJson?.Length ?? 0)} chars)...");
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Gemini API failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {body}");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        int promptTokens = 0, completionTokens = 0;
        if (root.TryGetProperty("usageMetadata", out var usage))
        {
            if (usage.TryGetProperty("promptTokenCount", out var pt)) promptTokens = pt.GetInt32();
            if (usage.TryGetProperty("candidatesTokenCount", out var ct2)) completionTokens = ct2.GetInt32();
        }
        string? text = null;
        if (root.TryGetProperty("candidates", out var cands) && cands.GetArrayLength() > 0)
        {
            var first = cands[0];
            if (first.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var rparts) && rparts.GetArrayLength() > 0)
                text = rparts[0].TryGetProperty("text", out var t) ? t.GetString() : null;
        }
        if (string.IsNullOrEmpty(text)) throw new InvalidOperationException($"Gemini returned no text. Full response: {body}");
        if (promptTokens == 0) promptTokens = (int)(json.Length / 4 + text.Length / 4);
        if (completionTokens == 0) completionTokens = text.Length / 4;
        Console.Error.WriteLine($"Tokens: prompt {promptTokens} → completion {completionTokens} (total {promptTokens+completionTokens})");
        return (text, promptTokens, completionTokens);
    }
}

