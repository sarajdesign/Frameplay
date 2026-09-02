using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;

namespace Frameplay;

/// <summary>
/// Persists per-provider API keys (and optional baseUrl) to a JSON file.
/// Path: %APPDATA%/Frameplay/config.json (Windows) or ~/.config/frameplay/config.json (Linux/macOS)
/// ApiKeys are DPAPI-protected (CurrentUser) on Windows; plain JSON fallback on other platforms.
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

    // TEG AnalysisConfig persisted (Phase 4) — 0=disabled (no cap) per soft/hard plan
    [JsonPropertyName("keyframeBudget")]
    public int? KeyframeBudget { get; set; }

    [JsonPropertyName("hardKeyframeLimit")]
    public int? HardKeyframeLimit { get; set; }

    [JsonPropertyName("tegPasses")]
    public int? TegPasses { get; set; }

    [JsonPropertyName("hardCutThreshold")]
    public double? HardCutThreshold { get; set; }

    [JsonPropertyName("gradualChangeThreshold")]
    public double? GradualChangeThreshold { get; set; }

    [JsonPropertyName("minimumShotDurationS")]
    public double? MinimumShotDurationS { get; set; }

    [JsonPropertyName("analysisMaxDimension")]
    public int? AnalysisMaxDimension { get; set; }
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

    private static string Protect(string plain)
    {
        if (!OperatingSystem.IsWindows()) return plain;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(plain);
            var prot = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            return "DPAPI:" + Convert.ToBase64String(prot);
        }
        catch { return plain; }
    }

    private static string Unprotect(string enc)
    {
        if (!enc.StartsWith("DPAPI:")) return enc;
        if (!OperatingSystem.IsWindows()) return enc;
        try
        {
            var prot = Convert.FromBase64String(enc.Substring(6));
            var bytes = ProtectedData.Unprotect(prot, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch { return enc; }
    }

    public static FrameplayConfig Load()
    {
        try
        {
            var path = ConfigPath;
            if (!File.Exists(path)) return new FrameplayConfig();
            var json = File.ReadAllText(path);
            var cfg = JsonSerializer.Deserialize<FrameplayConfig>(json);
            if (cfg != null && cfg.ApiKeys.Count > 0)
            {
                var dec = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in cfg.ApiKeys) dec[kv.Key] = Unprotect(kv.Value);
                cfg.ApiKeys = dec;
            }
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
            // Clone and protect ApiKeys for storage
            var toSave = new FrameplayConfig
            {
                ApiKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Provider = cfg.Provider,
                Model = cfg.Model,
                BaseUrl = cfg.BaseUrl,
                Output = cfg.Output,
                Video = cfg.Video,
                Fps = cfg.Fps,
                KeyframeBudget = cfg.KeyframeBudget,
                HardKeyframeLimit = cfg.HardKeyframeLimit,
                TegPasses = cfg.TegPasses,
                HardCutThreshold = cfg.HardCutThreshold,
                GradualChangeThreshold = cfg.GradualChangeThreshold,
                MinimumShotDurationS = cfg.MinimumShotDurationS,
                AnalysisMaxDimension = cfg.AnalysisMaxDimension,
            };
            foreach (var kv in cfg.ApiKeys) toSave.ApiKeys[kv.Key] = Protect(kv.Value);
            var json = JsonSerializer.Serialize(toSave, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, json);
            try { File.SetAttributes(path, FileAttributes.Normal); } catch { }
            // Best effort restrict ACL to current user on Windows
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    var fi = new FileInfo(path);
                    var acl = fi.GetAccessControl();
                    acl.SetAccessRuleProtection(true, false);
                    fi.SetAccessControl(acl);
                }
                catch { }
            }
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
