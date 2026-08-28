namespace Frameplay.Providers;

internal static class ProviderFactory
{
    private static readonly Dictionary<string, IVisionProvider> Providers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gemini"] = new GeminiProvider(),
        ["google"] = new GeminiProvider(),
        ["openai"] = new OpenAIProvider(),
        ["openai-compatible"] = new OpenAIProvider(),
        ["openrouter"] = new OpenAIProvider(),
        ["groq"] = new OpenAIProvider(),
        ["ollama"] = new OpenAIProvider(),
        ["anthropic"] = new AnthropicProvider(),
        ["claude"] = new AnthropicProvider(),
    };

    public static IVisionProvider Resolve(string? providerName, string model)
    {
        // Explicit provider wins
        if (!string.IsNullOrWhiteSpace(providerName))
        {
            if (Providers.TryGetValue(providerName.Trim(), out var p)) return p;
            throw new ArgumentException($"Unknown provider '{providerName}'. Supported: {string.Join(", ", Providers.Keys.Distinct(StringComparer.OrdinalIgnoreCase))}");
        }

        // Auto-detect from model prefix
        var m = model.ToLowerInvariant();

        if (m.StartsWith("gemini") || m.StartsWith("google/") || m.Contains("gemini"))
            return Providers["gemini"];

        if (m.StartsWith("claude") || m.Contains("anthropic"))
            return Providers["anthropic"];

        if (m.StartsWith("gpt-") || m.StartsWith("o1") || m.StartsWith("o3") || m.StartsWith("chatgpt") ||
            m.Contains("gpt") || m.StartsWith("openai/"))
            return Providers["openai"];

        // Heuristics for open-source vision models often served via OpenAI-compatible
        if (m.Contains("llava") || m.Contains("llama") || m.Contains("qwen") || m.Contains("mistral") || m.Contains("vision"))
            return Providers["openai"];

        // Default to OpenAI-compatible if model contains slash (e.g. openrouter/anthropic/claude-3.5)
        if (m.Contains("/"))
            return Providers["openai"];

        // Fallback to Gemini to preserve backward compat with original default
        if (m.StartsWith("gemini")) return Providers["gemini"];

        // Ultimate fallback: OpenAI-compatible (covers most self-hosted vision endpoints)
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

        // Generic fallbacks
        foreach (var env in new[] { "API_KEY", "LLM_API_KEY", "VISION_API_KEY" })
        {
            var v = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(v)) return v;
        }

        return null;
    }

    public static string ProviderHelp => """
        Providers: gemini (GEMINI_API_KEY), openai (OPENAI_API_KEY), anthropic (ANTHROPIC_API_KEY),
                   openrouter/groq/ollama via --base-url + openai-compatible.
        Auto-detected from --model if --provider omitted.
        """;
}
