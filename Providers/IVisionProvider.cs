namespace Frameplay.Providers;

internal interface IVisionProvider
{
    string Name { get; }
    string[] SupportedEnvVars { get; }

    Task<string> GenerateDirectorScriptAsync(
        IReadOnlyList<FrameData> frames,
        string model,
        string apiKey,
        string? baseUrl,
        CancellationToken ct = default);

    // Extended with graph injection and token metrics
    async Task<(string script, int promptTokens, int completionTokens)> GenerateDirectorScriptWithMetricsAsync(
        IReadOnlyList<FrameData> frames,
        string model,
        string apiKey,
        string? baseUrl,
        string? graphJson = null,
        CancellationToken ct = default)
    {
        // Default: call basic and estimate tokens (0 if not overridden)
        var s = await GenerateDirectorScriptAsync(frames, model, apiKey, baseUrl, ct);
        // Estimate: prompt ~ base64 length/4 + graph length/4, completion ~ script length/4
        int estPrompt = (int)(frames.Sum(f => f.Data.Length) * 1.33 / 4 + (graphJson?.Length ?? 0) / 4 + 500);
        int estComp = s.Length / 4;
        return (s, estPrompt, estComp);
    }
}
