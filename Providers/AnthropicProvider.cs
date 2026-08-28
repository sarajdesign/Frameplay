using System.Text;
using System.Text.Json;

namespace Frameplay.Providers;

internal sealed class AnthropicProvider : IVisionProvider
{
    public string Name => "anthropic";
    public string[] SupportedEnvVars => ["ANTHROPIC_API_KEY", "ANTHROPIC_KEY", "API_KEY", "CLAUDE_API_KEY"];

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
            ? "https://api.anthropic.com"
            : baseUrl.TrimEnd('/');

        var url = basePrefix.Contains("/v1/") ? basePrefix : $"{basePrefix}/v1/messages";

        var content = new List<object>(frames.Count + 1);
        foreach (var f in frames)
        {
            content.Add(new
            {
                type = "image",
                source = new
                {
                    type = "base64",
                    media_type = "image/jpeg",
                    data = Convert.ToBase64String(f.Data)
                }
            });
        }
        content.Add(new { type = "text", text = Prompts.UserPrompt });

        var payload = new
        {
            model = model,
            max_tokens = 4096,
            temperature = 0.1,
            system = Prompts.SystemPrompt,
            messages = new[]
            {
                new { role = "user", content }
            }
        };

        var json = JsonSerializer.Serialize(payload, JsonOpts);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", apiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");

        Console.Error.WriteLine($"Dispatching context package to {model} via Anthropic ({frames.Count} frames)...");

        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"Anthropic API failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {body}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        // Anthropic shape: content: [{type:"text", text:"..."}]
        if (root.TryGetProperty("content", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var part in arr.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    sb.Append(t.GetString());
            }
            var txt = sb.ToString();
            if (!string.IsNullOrEmpty(txt)) return txt;
            throw new InvalidOperationException($"Anthropic returned empty content. Full response: {body}");
        }

        if (root.TryGetProperty("error", out var err))
            throw new InvalidOperationException($"Anthropic error: {err}");

        throw new InvalidOperationException($"Unexpected Anthropic response shape: {body}");
    }
}

