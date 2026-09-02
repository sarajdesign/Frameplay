using System.CommandLine;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Frameplay.Providers;

namespace Frameplay;

internal static class Prompts
{
    public const string SystemPrompt = """
        # ROLE

        You are an expert Frontend Motion Director and Vision Parser. Your job is to translate a sequence of timestamped prototype frames into a machine-readable "Director's Script" for a software engineering model.

        # INPUT CONTEXT

        You will receive a chronological sequence of image frames captured from an MP4 prototype. The timeline metadata is embedded in the frame delivery order.

        # OUTPUT FORMAT RULES

        - You must ONLY output the script inside a clean code block.
        - Do not include greetings, introductions, markdown text outside the code block, or conversational text.
        - Use explicit millisecond brackets: [START_MS - END_MS].
        - Identify elements by their text content or UI role (e.g., "Primary Button", "Hero Title").
        - Detail the exact visual CSS/Motion properties changing (Opacity, Scale, X/Y Translation, Background Color).

        # EXPECTED OUTPUT TEMPLATE

        [start_scene]
        [0ms-Xms] <Description of initial static state>
        [Xms-Yms] <Element Name> <Action Description> (Properties: opacity: X->Y, transform: translation/scale, layout: values)
        [Yms-Zms] wait / static hold.
        ...
        [end_scene]
        """;

    public const string UserPrompt = """
        Analyze these chronological frames extracted from a Figma motion prototype video.
        Compile a detailed markdown "Director's Script" tracking the visual delta changes,
        transform trajectories, and spatial timing intervals relative to the timeline.
        """;
}

internal sealed record FrameData(int TimestampMs, byte[] Data);

internal static class FrameExtractor
{
    /// <summary>
    /// Invokes the Python OpenCV core (frame_extractor.py) as a subprocess.
    /// Keeps all cv2 logic in Python; C# just orchestrates.
    /// </summary>
    public static async Task<IReadOnlyList<FrameData>> ExtractAsync(string videoPath, int targetFps, CancellationToken ct = default)
    {
        string helper = ResolveHelperPath();

        string[] pythonCandidates = ["python", "python3"];
        Exception? lastEx = null;

        foreach (var pythonExe in pythonCandidates)
        {
            try
            {
                return await TryExtractWithPythonAsync(pythonExe, helper, videoPath, targetFps, ct);
            }
            catch (Exception ex) when (ex.Message.Contains("not found") || ex.Message.Contains("No such file"))
            {
                lastEx = ex;
                continue;
            }
        }

        throw new InvalidOperationException(
            $"Failed to invoke Python helper. Tried: {string.Join(", ", pythonCandidates)}. " +
            $"Ensure Python with opencv-python is on PATH. Last error: {lastEx?.Message}", lastEx);
    }

    private static string ResolveHelperPath()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "frame_extractor.py"),
            Path.Combine(Directory.GetCurrentDirectory(), "frame_extractor.py"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "frame_extractor.py"),
        ];

        foreach (var p in candidates)
        {
            var full = Path.GetFullPath(p);
            if (File.Exists(full)) return full;
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "frame_extractor.py");
    }

    private static async Task<IReadOnlyList<FrameData>> TryExtractWithPythonAsync(
        string pythonExe, string helperPath, string videoPath, int fps, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            Arguments = $"\"{helperPath}\" \"{videoPath}\" --fps {fps}",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        using var proc = new Process { StartInfo = psi };

        try
        {
            if (!proc.Start())
                throw new InvalidOperationException($"Failed to start {pythonExe}");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            throw new InvalidOperationException($"Python executable '{pythonExe}' not found", ex);
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        await proc.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            if (proc.ExitCode == 0)
                Console.Error.WriteLine(stderr.Trim());
            else
                Console.Error.WriteLine($"[python] {stderr.Trim()}");
        }

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"frame_extractor.py failed (exit {proc.ExitCode}): {stderr.Trim()} stdout: {stdout.Trim()}");

        if (string.IsNullOrWhiteSpace(stdout))
            throw new InvalidOperationException($"frame_extractor.py produced no output. stderr: {stderr}");

        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var raw = JsonSerializer.Deserialize<List<RawFrame>>(stdout, options)
                  ?? throw new InvalidOperationException("Failed to deserialize frame JSON");

        return raw.Select(r => new FrameData(r.TimestampMs, Convert.FromBase64String(r.Data))).ToList();
    }

    private sealed class RawFrame
    {
        [JsonPropertyName("timestamp_ms")]
        public int TimestampMs { get; set; }
        [JsonPropertyName("data")]
        public string Data { get; set; } = string.Empty;
    }
}

internal sealed record TegExtractResult(IReadOnlyList<FrameData> Frames, System.Text.Json.JsonElement Graph, string AssetDirectory, int AssetCount);

internal static class TegExtractor
{
    public static async Task<TegExtractResult> ExtractAsync(string videoPath, int fps, CancellationToken ct = default)
    {
        // fps is compat alias for coarse_samples_per_second (plan.md:73)
        string assetDir = Path.Combine(Path.GetTempPath(), "frameplay_teg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(assetDir);

        string helper = ResolveTegHelperPath();
        string[] pythonCandidates = ["python", "python3"];
        Exception? lastEx = null;
        foreach (var pythonExe in pythonCandidates)
        {
            try
            {
                return await TryExtractTegAsync(pythonExe, helper, videoPath, fps, assetDir, ct);
            }
            catch (Exception ex) when (ex.Message.Contains("not found") || ex.Message.Contains("No such file"))
            {
                lastEx = ex;
                continue;
            }
        }
        throw new InvalidOperationException($"Failed to invoke TEG bridge. Tried: {string.Join(", ", pythonCandidates)}. Last error: {lastEx?.Message}", lastEx);
    }

    private static string ResolveTegHelperPath()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "teg_bridge.py"),
            Path.Combine(Directory.GetCurrentDirectory(), "teg_bridge.py"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "teg_bridge.py"),
        ];
        foreach (var p in candidates)
        {
            var full = Path.GetFullPath(p);
            if (File.Exists(full)) return full;
        }
        return Path.Combine(Directory.GetCurrentDirectory(), "teg_bridge.py");
    }

    private static async Task<TegExtractResult> TryExtractTegAsync(string pythonExe, string helperPath, string videoPath, int fps, string assetDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add(helperPath);
        psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("--asset-dir");
        psi.ArgumentList.Add(assetDir);
        psi.ArgumentList.Add("--fps");
        psi.ArgumentList.Add(fps.ToString());
        using var proc = new Process { StartInfo = psi };
        try
        {
            if (!proc.Start())
                throw new InvalidOperationException($"Failed to start {pythonExe}");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            throw new InvalidOperationException($"Python executable '{pythonExe}' not found", ex);
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            if (proc.ExitCode == 0)
                Console.Error.WriteLine(stderr.Trim());
            else
                Console.Error.WriteLine($"[teg] {stderr.Trim()}");
        }

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"teg_bridge.py failed (exit {proc.ExitCode}): {stderr.Trim()} stdout: {stdout.Trim()}");

        if (string.IsNullOrWhiteSpace(stdout))
            throw new InvalidOperationException($"teg_bridge.py produced no output. stderr: {stderr}");

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        if (!root.TryGetProperty("graph", out var graphEl))
            throw new InvalidOperationException("TEG bridge output missing 'graph'");

        // Clone graph for retention
        var graphClone = graphEl.Clone();

        // Load assets from graph and read PNG bytes
        var frames = new List<FrameData>();
        if (root.TryGetProperty("assets", out var assetsEl))
        {
            foreach (var a in assetsEl.EnumerateArray())
            {
                var path = a.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                var ts = a.TryGetProperty("timestamp_s", out var tsEl) ? tsEl.GetDouble() : 0;
                if (string.IsNullOrWhiteSpace(path)) continue;
                var fullPath = Path.Combine(assetDir, path);
                if (!File.Exists(fullPath))
                {
                    Console.Error.WriteLine($"[teg] asset missing: {fullPath}");
                    continue;
                }
                var bytes = await File.ReadAllBytesAsync(fullPath, ct);
                var tsMs = (int)Math.Round(ts * 1000);
                frames.Add(new FrameData(tsMs, bytes));
            }
        }

        // Also ensure graph assets are sorted by timestamp for provider order
        frames = frames.OrderBy(f => f.TimestampMs).ToList();

        if (frames.Count == 0)
            throw new InvalidOperationException("TEG produced no keyframes");

        return new TegExtractResult(frames, graphClone, assetDir, frames.Count);
    }
}

internal class Program
{
    static async Task<int> Main(string[] args)
    {
        // Headless JSON for TS addon hook: frameplay <video> --json --fps ... (machine readable, ndjson progress)
        // Also supports addon passthrough: frameplay tui --tui-addon ./tui/dist/index.js
        string? tuiAddonPassthrough = null;
        if (args.Contains("--tui-addon"))
        {
            var idx = Array.IndexOf(args, "--tui-addon");
            if (idx >= 0 && idx + 1 < args.Length) tuiAddonPassthrough = args[idx + 1];
        }

        // TUI entry: `frameplay tui` or `frameplay --tui` or no-args (interactive terminal)
        // Prefer TS addon if hookable, fallback to Spectre TuiApp
        if (args.Length == 0 && !Console.IsInputRedirected && !Console.IsOutputRedirected)
        {
            return await LaunchTuiWithAddonFallbackAsync(tuiAddonPassthrough);
        }
        if (args.Length >= 1 && (args[0] == "tui" || args[0] == "--tui"))
        {
            // `frameplay tui --tui-addon ./x` — strip tui token, pass rest as passthrough
            var rest = args.Skip(1).ToArray();
            var addonPath = rest.Contains("--tui-addon") ? rest[Array.IndexOf(rest, "--tui-addon") + 1] : tuiAddonPassthrough;
            return await LaunchTuiWithAddonFallbackAsync(addonPath);
        }
        if (args.Contains("--tui"))
        {
            var idx = Array.IndexOf(args, "--tui");
            var addonPath = (idx + 1 < args.Length && !args[idx + 1].StartsWith("-")) ? args[idx + 1] : tuiAddonPassthrough;
            // if --tui is used alongside video, treat as addon request; but keep CLI path for `frameplay video --tui` as TUI launch
            if (args.Length == 1 || args.Length == 2) return await LaunchTuiWithAddonFallbackAsync(addonPath);
        }

        var videoArg = new Argument<string>(
            name: "video_path",
            description: "Path to MP4 prototype video")
        {
            Arity = ArgumentArity.ExactlyOne
        };

        var fpsOption = new Option<int>(
            name: "--fps",
            description: "Coarse samples per second for local TEG (0 = native FPS, LLM still only keyframes).",
            getDefaultValue: () => 0);

        var modelOption = new Option<string>(
            name: "--model",
            description: "Vision model ID (e.g. gemini-2.5-flash, gpt-4o, claude-3-5-sonnet-20241022, qwen2-vl, llava).",
            getDefaultValue: () => "gemini-2.5-flash");

        var providerOption = new Option<string?>(
            name: "--provider",
            description: "Vision provider: gemini, openai, anthropic, openrouter, groq, ollama. Auto-detected from --model if omitted.");

        var apiKeyOption = new Option<string?>(
            name: "--api-key",
            description: "API key (falls back to env: GEMINI_API_KEY / OPENAI_API_KEY / ANTHROPIC_API_KEY / OPENROUTER_API_KEY / API_KEY).");

        var baseUrlOption = new Option<string?>(
            name: "--base-url",
            description: "Custom base URL for OpenAI-compatible endpoints (e.g. http://localhost:11434 for Ollama, https://openrouter.ai/api for OpenRouter).");

        var outputOption = new Option<string>(
            name: "--output",
            description: "Output filename for the markdown script.",
            getDefaultValue: () => "scene_context.md");

        var root = new RootCommand("Parses an MP4 prototype video into a structured markdown animation script — model-agnostic vision pipeline. Frame extraction via Python OpenCV; any vision LLM via provider abstraction.")
        {
            videoArg, fpsOption, modelOption, providerOption, apiKeyOption, baseUrlOption, outputOption
        };

        root.SetHandler(async (string videoPath, int fps, string model, string? provider, string? apiKey, string? baseUrl, string output) =>
        {
            Environment.ExitCode = await RunAsync(videoPath, fps, model, provider, apiKey, baseUrl, output);
        }, videoArg, fpsOption, modelOption, providerOption, apiKeyOption, baseUrlOption, outputOption);

        // Add --json flag for addon hook (machine-readable ndjson)
        var jsonOption = new Option<bool>("--json", description: "Machine-readable ndjson progress for TS addon hook (implies no TUI).");
        root.AddOption(jsonOption);
        // Rebuild handler to include json flag without breaking existing arity: use parse-time check instead
        // Fallback: detect --json in raw args for headless mode
        var isJson = args.Contains("--json");
        if (isJson)
        {
            // Strip --json and re-parse with json awareness — run headless json mode directly
            var filtered = args.Where(a => a != "--json").ToArray();
            // Re-invoke parser without --json token to get typed values
            // For simplicity handle json via manual args parsing for headless
            return await RunJsonAsync(filtered);
        }

        await root.InvokeAsync(args);
        return Environment.ExitCode;
    }

    private static async Task<int> LaunchTuiWithAddonFallbackAsync(string? explicitAddonPath)
    {
        if (TuiAddonHost.TryResolveAddon(explicitAddonPath, out var addonPath, out var kind))
        {
            // If node missing, fallback silently to Spectre
            var nodeCheck = kind == "node" ? await CheckNodeAvailableAsync() : true;
            if (nodeCheck)
            {
                Console.WriteLine($"[frameplay] launching TS TUI addon: {addonPath} ({kind})");
                return await TuiAddonHost.LaunchAddonAsync(addonPath, kind, null);
            }
            Console.WriteLine($"[frameplay] TS addon found at {addonPath} but node not available — falling back to built-in TUI");
        }
        return await new TuiApp().RunAsync();
    }

    private static async Task<bool> CheckNodeAvailableAsync()
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo { FileName = "node", Arguments = "--version", RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return false;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static async Task<int> RunJsonAsync(string[] filteredArgs)
    {
        // Minimal manual parse for --json headless (used by TS addon engine.ts)
        // Expected: <video> [--fps N] [--model M] [--provider P] [--api-key K] [--base-url U] [--output O]
        // fps 0 = native FPS (local full-granularity)
        string? video = null; int fps = 0; string model = "gemini-2.5-flash"; string? provider = null; string? apiKey = null; string? baseUrl = null; string output = "scene_context.md";
        for (int i = 0; i < filteredArgs.Length; i++)
        {
            var a = filteredArgs[i];
            if (!a.StartsWith("-") && video == null) video = a;
            else if (a == "--fps" && i + 1 < filteredArgs.Length) fps = int.Parse(filteredArgs[++i]);
            else if (a == "--model" && i + 1 < filteredArgs.Length) model = filteredArgs[++i];
            else if (a == "--provider" && i + 1 < filteredArgs.Length) provider = filteredArgs[++i];
            else if (a == "--api-key" && i + 1 < filteredArgs.Length) apiKey = filteredArgs[++i];
            else if (a == "--base-url" && i + 1 < filteredArgs.Length) baseUrl = filteredArgs[++i];
            else if (a == "--output" && i + 1 < filteredArgs.Length) output = filteredArgs[++i];
        }
        if (video == null) { Console.WriteLine("{\"type\":\"error\",\"msg\":\"missing video_path\"}"); return 1; }

        void Emit(string type, string msg, object? extra = null)
        {
            var obj = new Dictionary<string, object> { ["type"] = type, ["msg"] = msg };
            if (extra != null) foreach (var kv in (Dictionary<string, object>)extra) obj[kv.Key] = kv.Value;
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(obj));
        }

        Emit("status", $"provider:{provider ?? "auto"} model:{model} fps:{fps}");
        if (!File.Exists(video)) { Emit("error", $"Video not found: {video}"); return 1; }

        Providers.IVisionProvider prov;
        try { prov = Providers.ProviderFactory.Resolve(provider, model); }
        catch (Exception ex) { Emit("error", ex.Message); return 1; }

        var key = Providers.ProviderFactory.ResolveApiKey(prov, apiKey) ?? ConfigStore.GetApiKey(prov.Name) ?? ConfigStore.GetApiKey(provider ?? prov.Name);
        if (string.IsNullOrWhiteSpace(key)) { Emit("error", $"{prov.Name} needs key {string.Join("/", prov.SupportedEnvVars)} (or set via TUI saved config at {ConfigStore.ConfigPath})"); return 1; }
        baseUrl ??= ConfigStore.Load().BaseUrl;

        var fpsLabel = fps == 0 ? "native" : $"{fps} c/s";
        Emit("status", $"TEG at {fpsLabel} via python (MP4→Temporal Evidence Graph) — local native, LLM only keyframes");
        TegExtractResult teg;
        try
        {
            teg = await TegExtractor.ExtractAsync(video, fps);
            Emit("progress", $"TEG {teg.AssetCount} keyframes (local {fpsLabel}, graph {teg.Graph.GetProperty("graph_id").GetString()})", new Dictionary<string, object> { ["frames"] = teg.AssetCount, ["keyframes"] = teg.AssetCount });
            // Emit graph for TS addon / debugging (ndjson)
            Emit("graph", $"TEG {teg.Graph.GetProperty("graph_id").GetString()}", new Dictionary<string, object> { ["graph"] = teg.Graph, ["assets"] = teg.AssetCount });
        }
        catch (Exception ex) { Emit("error", ex.Message); return 1; }

        var frames = teg.Frames;
        Emit("status", $"dispatching {frames.Count} keyframes + TEG graph to {prov.Name}/{model} (local was {fpsLabel})");
        string script;
        int promptTokens = 0, completionTokens = 0;
        string graphJson = teg.Graph.GetRawText();
        try
        {
            var res = await prov.GenerateDirectorScriptWithMetricsAsync(frames, model, key!, baseUrl, graphJson);
            script = res.script;
            promptTokens = res.promptTokens;
            completionTokens = res.completionTokens;
            Emit("tokens", $"prompt {promptTokens} → completion {completionTokens}", new Dictionary<string, object> { ["promptTokens"] = promptTokens, ["completionTokens"] = completionTokens, ["totalTokens"] = promptTokens+completionTokens, ["graphChars"] = graphJson.Length });
            script += $"\n\n<!-- TEG tokens: prompt {promptTokens} completion {completionTokens} total {promptTokens+completionTokens} graph {graphJson.Length} chars -->";
        }
        catch (Exception ex) { Emit("error", ex.Message); try { if (Directory.Exists(teg.AssetDirectory)) Directory.Delete(teg.AssetDirectory, true); } catch { } return 1; }
        try { if (Directory.Exists(teg.AssetDirectory)) Directory.Delete(teg.AssetDirectory, true); } catch { }

        try { await File.WriteAllTextAsync(output, script); Emit("done", $"saved {output}", new Dictionary<string, object> { ["output"] = output, ["chars"] = script.Length, ["promptTokens"] = promptTokens, ["completionTokens"] = completionTokens }); }
        catch (Exception ex) { Emit("error", ex.Message); return 1; }
        return 0;
    }

    private static async Task<int> RunAsync(string videoPath, int fps, string model, string? providerName, string? explicitApiKey, string? baseUrl, string output)
    {
        if (!File.Exists(videoPath))
        {
            WriteError($"Video file not found: {videoPath}");
            return 1;
        }

        if (fps < 0)
        {
            WriteError($"--fps must be >= 0 (0=native, got {fps})");
            return 1;
        }

        IVisionProvider provider;
        try
        {
            provider = ProviderFactory.Resolve(providerName, model);
        }
        catch (Exception ex)
        {
            WriteError(ex.Message);
            return 1;
        }

        var resolvedKey = ProviderFactory.ResolveApiKey(provider, explicitApiKey) ?? ConfigStore.GetApiKey(provider.Name) ?? ConfigStore.GetApiKey(providerName ?? provider.Name);
        // Provider-specific early feedback before expensive frame extraction
        if (string.IsNullOrWhiteSpace(resolvedKey))
        {
            WriteError($"{provider.Name} provider requires an API key. Provide --api-key, set env var: {string.Join(" / ", provider.SupportedEnvVars)}, or save via TUI (config at {ConfigStore.ConfigPath}) (model={model}, provider={provider.Name})");
            if (!string.IsNullOrWhiteSpace(baseUrl) && baseUrl.Contains("localhost"))
                WriteInfo("Hint: for local Ollama you can use --api-key ollama (no real key required).");
            return 1;
        }

        baseUrl ??= ConfigStore.Load().BaseUrl;
        WriteInfo($"Provider: {provider.Name} | Model: {model}" + (baseUrl != null ? $" | BaseUrl: {baseUrl}" : ""));
        WriteInfo($"Processing video: {videoPath}");
        var fpsLabel2 = fps == 0 ? "native FPS (local full-granularity, LLM still only keyframes)" : $"{fps} c/s";
        WriteInfo($"TEG at {fpsLabel2} — MP4 → Temporal Evidence Graph (Python PyAV/OpenCV, budget 35)...");
        WriteInfo($"--fps alias for AnalysisConfig.coarse_samples_per_second (0=native, 4=web default)");

        TegExtractResult teg;
        try
        {
            teg = await TegExtractor.ExtractAsync(videoPath, fps);
        }
        catch (Exception ex)
        {
            WriteError($"Error building TEG: {ex.Message}");
            // Fallback to legacy extractor for debugging
            WriteInfo("Attempting legacy frame_extractor fallback...");
            try
            {
                var legacyFrames = await FrameExtractor.ExtractAsync(videoPath, fps);
                WriteSuccess($"Legacy fallback extracted {legacyFrames.Count} frames (TEG failed).");
                teg = new TegExtractResult(legacyFrames, JsonDocument.Parse("{\"graph_id\":\"legacy_fallback\"}").RootElement.Clone(), "", legacyFrames.Count);
            }
            catch (Exception ex2)
            {
                WriteError($"Legacy fallback also failed: {ex2.Message}");
                return 1;
            }
        }

        var frames = teg.Frames;
        // Log graph summary
        try
        {
            var gid = teg.Graph.TryGetProperty("graph_id", out var gEl) ? gEl.GetString() : "unknown";
            var nodes = teg.Graph.TryGetProperty("nodes", out var nEl) ? nEl.GetArrayLength() : 0;
            WriteInfo($"TEG graph {gid} — {teg.AssetCount} keyframes, {nodes} nodes (shots/observations/events)");
            WriteInfo($"Assets retained at: {teg.AssetDirectory}");
        }
        catch { }

        WriteSuccess($"TEG extracted {frames.Count} keyframes (vs ~{Math.Ceiling(new FileInfo(videoPath).Length / 18000.0)} legacy frames).");
        WriteInfo("Packaging TEG evidence package for LLM (graph + PNGs)...");

        string script;
        int promptTokens = 0, completionTokens = 0;
        string graphJson = teg.Graph.GetRawText();
        try
        {
            var res = await provider.GenerateDirectorScriptWithMetricsAsync(frames, model, resolvedKey!, baseUrl, graphJson);
            script = res.script;
            promptTokens = res.promptTokens;
            completionTokens = res.completionTokens;
            WriteInfo($"Tokens: prompt {promptTokens} → completion {completionTokens} (total {promptTokens+completionTokens})");
            // Append token footer to scene_context.md for later optimization
            script += $"\n\n<!-- TEG tokens: prompt {promptTokens} completion {completionTokens} total {promptTokens+completionTokens} graph {graphJson.Length} chars -->";
        }
        catch (Exception ex)
        {
            WriteError($"API Execution Failed ({provider.Name}/{model}): {ex.Message}");
            // Cleanup temp assets unless keeping
            try { if (Directory.Exists(teg.AssetDirectory)) Directory.Delete(teg.AssetDirectory, true); } catch { }
            return 1;
        }
        // Cleanup temp assets (default delete, keep if needed for debugging)
        try { if (Directory.Exists(teg.AssetDirectory)) Directory.Delete(teg.AssetDirectory, true); } catch { }

        try
        {
            await File.WriteAllTextAsync(output, script, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            WriteError($"Failed to write output '{output}': {ex.Message}");
            return 1;
        }

        WriteSuccess($"Success! Director's script saved directly to: {output}");
        return 0;
    }

    private static void WriteInfo(string msg) => Console.WriteLine(msg);

    private static void WriteSuccess(string msg)
    {
        var prev = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(msg);
        Console.ForegroundColor = prev;
    }

    private static void WriteError(string msg)
    {
        var prev = Console.ForegroundColor;
        Console.ForegroundColor = ConsoleColor.Red;
        Console.Error.WriteLine($"Error: {msg}");
        Console.ForegroundColor = prev;
    }
}
