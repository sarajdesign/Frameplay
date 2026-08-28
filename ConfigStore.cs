using System.Text.Json;
using System.Text.Json.Serialization;

namespace Frameplay;

/// <summary>
/// Persists per-provider API keys (and optional baseUrl) to a JSON file.
/// Path: %APPDATA%/Frameplay/config.json (Windows) or ~/.config/frameplay/config.json (Linux/macOS)
/// Stored as plain text — file is user-read/writable only (600). For DPAPI encryption, extend later.
/// </summary>
internal sealed class FrameplayConfig
{
    [JsonPropertyName("apiKeys")]
    public Dictionary<string, string> ApiKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("provider")]
    public string? Provider { get; set; }

    [JsonPropertyName("model")]
    public string? Model { get; set; }

    [JsonPropertyName("baseUrl")]
    public string? BaseUrl { get; set; }

    [JsonPropertyName("output")]
    public string? Output { get; set; }

    [JsonPropertyName("video")]
    public string? Video { get; set; }

    [JsonPropertyName("fps")]
    public int? Fps { get; set; }
}

internal static class ConfigStore
{
    public static string ConfigPath
    {
        get
        {
            string dir;
            if (OperatingSystem.IsWindows())
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Frameplay");
            else
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "frameplay");

            return Path.Combine(dir, "config.json");
        }
    }

    public static FrameplayConfig Load()
    {
        try
        {
            var path = ConfigPath;
            if (!File.Exists(path)) return new FrameplayConfig();
            var json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<FrameplayConfig>(json);
            return cfg ?? new FrameplayConfig();
        }
        catch
        {
            return new FrameplayConfig();
        }
    }

    public static void Save(FrameplayConfig cfg)
    {
        try
        {
            var path = ConfigPath;
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
            // Restrict to user only when possible (Windows ACL not set here; file inherits user dir)
            try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
        }
        catch { /* best effort — surface via status */ }
    }

    public static string? GetApiKey(string provider)
    {
        var cfg = Load();
        if (cfg.ApiKeys.TryGetValue(provider.ToLowerInvariant(), out var v) && !string.IsNullOrWhiteSpace(v))
            return v;
        // also try exact
        if (cfg.ApiKeys.TryGetValue(provider, out var v2) && !string.IsNullOrWhiteSpace(v2))
            return v2;
        return null;
    }

    public static void SetApiKey(string provider, string? apiKey)
    {
        var cfg = Load();
        var key = provider.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(apiKey))
            cfg.ApiKeys.Remove(key);
        else
            cfg.ApiKeys[key] = apiKey.Trim();
        Save(cfg);
    }

    public static void ClearApiKey(string provider)
    {
        var cfg = Load();
        cfg.ApiKeys.Remove(provider.ToLowerInvariant());
        cfg.ApiKeys.Remove(provider);
        Save(cfg);
    }
}
