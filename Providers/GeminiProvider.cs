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
            parts.Add(new
            {
                inline_data = new
                {
                    mime_type = "image/jpeg",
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
}

