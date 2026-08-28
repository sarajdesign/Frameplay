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
}
