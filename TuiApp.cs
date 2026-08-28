using Spectre.Console;
using Frameplay.Providers;

namespace Frameplay;

/// <summary>
/// Opencode/Claude-inspired TUI — proper alternate-screen, in-place render, no bell.
/// </summary>
internal sealed class TuiApp
{
    private readonly TuiState _state = new();
    private int _active = 0;
    private string? _status = null;
    private bool _isError = false;
    private readonly List<string> _log = new();

    private readonly string[] _fields = ["Video", "FPS", "Provider", "Model", "API Key", "Base URL", "Output"];
    private readonly string[] _providerOptions = ["auto", "gemini", "openai", "anthropic", "openrouter", "groq", "ollama"];
    private readonly Dictionary<string, string[]> _modelsByProvider = new()
    {
        ["gemini"] = ["gemini-2.5-flash", "gemini-2.5-pro", "gemini-1.5-pro"],
        ["openai"] = ["gpt-4o", "gpt-4o-mini", "gpt-4-turbo", "o1", "o1-mini"],
        ["anthropic"] = ["claude-3-5-sonnet-20241022", "claude-3-5-haiku-20241022", "claude-3-opus-20240229"],
        ["openrouter"] = ["openrouter/auto", "anthropic/claude-3.5-sonnet", "openai/gpt-4o"],
        ["groq"] = ["llama-3.2-90b-vision-preview", "llava-v1.5-7b"],
        ["ollama"] = ["llava", "llava:13b", "bakllava", "qwen2-vl"],
        ["auto"] = ["gemini-2.5-flash", "gpt-4o", "claude-3-5-sonnet-20241022", "qwen2-vl", "llava"],
    };

    public async Task<int> RunAsync()
    {
        _state.Output = "scene_context.md";
        _state.Fps = 15;
        _state.Provider = "auto";
        _state.Model = "gemini-2.5-flash";

        var prevCursorVisible = Console.CursorVisible;
        var prevTreatCtrlC = Console.TreatControlCAsInput;
        Console.CursorVisible = false;
        Console.TreatControlCAsInput = true;
        EnterAltBuffer();
        try
        {
            while (true)
            {
                Render();

                var key = Console.ReadKey(intercept: true);

                if (key.Key == ConsoleKey.Escape)
                    return 0;

                if (key is { Key: ConsoleKey.Enter, Modifiers: ConsoleModifiers.Control } or { Key: ConsoleKey.F5 })
                {
                    await ExecutePipelineAsync();
                    continue;
                }

                switch (key.Key)
                {
                    case ConsoleKey.Tab:
                        _active = key.Modifiers.HasFlag(ConsoleModifiers.Shift)
                            ? (_active - 1 + _fields.Length) % _fields.Length
                            : (_active + 1) % _fields.Length;
                        break;
                    case ConsoleKey.UpArrow:
                        _active = (_active - 1 + _fields.Length) % _fields.Length;
                        break;
                    case ConsoleKey.DownArrow:
                        _active = (_active + 1) % _fields.Length;
                        break;
                    case ConsoleKey.Enter:
                        LeaveAltBuffer();
                        Console.CursorVisible = true;
                        await EditFieldAsync(_active);
                        Console.CursorVisible = false;
                        EnterAltBuffer();
                        break;
                    default:
                        // swallow all other keys silently — no beep, no spam beyond the single Render() at loop top
                        break;
                }
            }
        }
        finally
        {
            LeaveAltBuffer();
            Console.CursorVisible = prevCursorVisible;
            Console.TreatControlCAsInput = prevTreatCtrlC;
            Console.WriteLine();
        }
    }

    private static void EnterAltBuffer()
    {
        try { Console.Write("\x1b[?1049h"); } catch { }
        try { AnsiConsole.Console.Cursor.Hide(); } catch { }
        try { Console.Clear(); } catch { }
    }

    private static void LeaveAltBuffer()
    {
        try { Console.Write("\x1b[?1049l"); } catch { }
        try { AnsiConsole.Console.Cursor.Show(); } catch { }
    }

    private async Task EditFieldAsync(int idx)
    {
        AnsiConsole.Clear();
        try
        {
            switch (idx)
            {
                case 0:
                {
                    var path = PromptText("Video path", _state.VideoPath ?? "", "e.g. ./prototype.mp4");
                    if (path != null) _state.VideoPath = path.Trim().Trim('"');
                    break;
                }
                case 1:
                {
                    var fpsStr = PromptText("FPS (1-60)", _state.Fps.ToString(), "e.g. 15");
                    if (int.TryParse(fpsStr, out var fps) && fps is >= 1 and <= 60) _state.Fps = fps;
                    else if (fpsStr != null) { _status = "FPS must be 1-60"; _isError = true; }
                    break;
                }
                case 2:
                {
                    var p = AnsiConsole.Prompt(
                        new SelectionPrompt<string>()
                            .Title("Select [cyan]provider[/] (auto = detect from model)")
                            .AddChoices(_providerOptions)
                            .HighlightStyle(new Style(Color.Cyan1)));
                    _state.Provider = p;
                    if (_state.Provider != "auto" && !_modelsByProvider[_state.Provider].Contains(_state.Model))
                        _state.Model = _modelsByProvider[_state.Provider][0];
                    break;
                }
                case 3:
                {
                    var provKey = _state.Provider == "auto" ? "auto" : _state.Provider;
                    var choices = _modelsByProvider.TryGetValue(provKey, out var arr) ? arr : _modelsByProvider["auto"];
                    var all = choices.Concat(["<custom>"]).ToArray();
                    var sel = AnsiConsole.Prompt(
                        new SelectionPrompt<string>()
                            .Title($"Select [cyan]model[/] for [grey]{_state.Provider}[/]")
                            .AddChoices(all)
                            .HighlightStyle(new Style(Color.Cyan1)));
                    if (sel == "<custom>")
                    {
                        var custom = PromptText("Custom model id", _state.Model, "e.g. my-vision-model");
                        if (!string.IsNullOrWhiteSpace(custom)) _state.Model = custom.Trim();
                    }
                    else _state.Model = sel;
                    break;
                }
                case 4:
                {
                    var k = AnsiConsole.Prompt(
                        new TextPrompt<string>("API key (leave empty to use env)")
                            .PromptStyle("grey")
                            .AllowEmpty()
                            .Secret());
                    _state.ApiKey = string.IsNullOrWhiteSpace(k) ? null : k.Trim();
                    break;
                }
                case 5:
                {
                    var u = PromptText("Base URL (empty = default)", _state.BaseUrl ?? "", "e.g. http://localhost:11434");
                    _state.BaseUrl = string.IsNullOrWhiteSpace(u) ? null : u.Trim();
                    break;
                }
                case 6:
                {
                    var o = PromptText("Output file", _state.Output, "e.g. scene_context.md");
                    if (!string.IsNullOrWhiteSpace(o)) _state.Output = o.Trim();
                    break;
                }
            }
        }
        finally
        {
            AnsiConsole.Clear();
        }
        await Task.CompletedTask;
    }

    private static string? PromptText(string label, string current, string placeholder)
    {
        var prompt = new TextPrompt<string>($"[grey]{label}[/] [dim](current: {Markup.Escape(current.Length > 0 ? current : placeholder)})[/]")
            .PromptStyle("white")
            .AllowEmpty()
            .ShowChoices(false);
        prompt.DefaultValue(current);
        return AnsiConsole.Prompt(prompt);
    }

    private async Task ExecutePipelineAsync()
    {
        _log.Clear();
        _status = null;

        if (string.IsNullOrWhiteSpace(_state.VideoPath) || !File.Exists(_state.VideoPath))
        {
            _status = $"Video not found: {_state.VideoPath}";
            _isError = true;
            return;
        }

        IVisionProvider provider;
        try { provider = ProviderFactory.Resolve(_state.Provider == "auto" ? null : _state.Provider, _state.Model); }
        catch (Exception ex) { _status = ex.Message; _isError = true; return; }

        var key = ProviderFactory.ResolveApiKey(provider, _state.ApiKey);
        if (string.IsNullOrWhiteSpace(key))
        {
            _status = $"{provider.Name} needs key — set {string.Join("/", provider.SupportedEnvVars)} or fill API Key";
            _isError = true;
            if (_state.BaseUrl?.Contains("localhost") == true)
                _log.Add("hint: for ollama use --api-key ollama");
            return;
        }

        LeaveAltBuffer();
        try
        {
            await AnsiConsole.Live(BuildLivePanel("Starting…"))
                .StartAsync(async ctx =>
                {
                    void Update(string msg)
                    {
                        _log.Add(msg);
                        if (_log.Count > 8) _log.RemoveAt(0);
                        ctx.UpdateTarget(BuildLivePanel(msg));
                        ctx.Refresh();
                    }

                    try
                    {
                        Update($"Provider: {provider.Name}  Model: {_state.Model}  FPS: {_state.Fps}");
                        Update($"Slicing frames at {_state.Fps} FPS… (Python OpenCV)");
                        var frames = await FrameExtractor.ExtractAsync(_state.VideoPath!, _state.Fps);
                        Update($"Extracted {frames.Count} frames");
                        Update($"Dispatching {frames.Count} frames to {provider.Name}/{_state.Model}…");
                        var script = await provider.GenerateDirectorScriptAsync(frames, _state.Model, key!, _state.BaseUrl);
                        await File.WriteAllTextAsync(_state.Output, script);
                        Update($"Saved → {_state.Output}  ({script.Length} chars)");
                        _status = $"Success — {_state.Output}";
                        _isError = false;
                    }
                    catch (Exception ex)
                    {
                        Update($"Error: {ex.Message}");
                        _status = ex.Message;
                        _isError = true;
                    }
                });

            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("[dim]Press any key to continue…[/]");
            Console.ReadKey(intercept: true);
        }
        finally
        {
            EnterAltBuffer();
        }
    }

    private Panel BuildLivePanel(string lastMsg)
    {
        var content = string.Join("\n", _log.Select(l => $"[grey]{Markup.Escape(l)}[/]"));
        if (string.IsNullOrEmpty(content)) content = "[dim]idle[/]";
        var grid = new Grid().AddColumn();
        grid.AddRow(new Markup(content));
        grid.AddRow(new Markup($"[{( _isError ? "red" : "cyan")}]{Markup.Escape(lastMsg)}[/]"));
        return new Panel(grid)
            .Header(" [white]frameplay[/] — run log ", Justify.Left)
            .BorderColor(Color.Grey)
            .RoundedBorder()
            .Expand();
    }

    private void Render()
    {
        // In-place: home + panels + erase tail — no scroll, no flicker
        try { Console.SetCursorPosition(0, 0); } catch { AnsiConsole.Clear(); }

        var header = new Panel(new Markup("[white]frameplay[/] [dim]— model-agnostic director's script  •  Python OpenCV + vision LLM[/]"))
            .BorderColor(Color.Grey).RoundedBorder().Expand();
        var form = new Grid(); form.AddColumn(); form.AddColumn();
        for (int i = 0; i < _fields.Length; i++)
        {
            var isActive = i == _active;
            var label = _fields[i];
            var value = GetFieldValue(i);
            var display = isActive ? $"[black on cyan] {Markup.Escape(value)} [/]" : $"[white]{Markup.Escape(value)}[/]";
            if (string.IsNullOrWhiteSpace(value) && !isActive) display = "[dim]—[/]";
            var prefix = isActive ? "[cyan]›[/] " : "  ";
            var labelStyle = isActive ? "[cyan]" : "[grey]";
            form.AddRow(new Markup($"{prefix}{labelStyle}{label}[/]"), new Markup(display));
        }
        var formPanel = new Panel(form).Header(" [grey]configuration[/] ", Justify.Left).BorderColor(Color.Grey).RoundedBorder().Expand();
        var statusText = _status == null
            ? "[dim]ready — Tab/↑↓ navigate • Enter edit • Ctrl+Enter/F5 run • Esc quit[/]"
            : _isError ? $"[red]{Markup.Escape(_status)}[/]" : $"[green]{Markup.Escape(_status)}[/]";
        var statusPanel = new Panel(new Markup(statusText)).BorderColor(_isError ? Color.Red : Color.Grey).RoundedBorder().Expand();

        AnsiConsole.Write(header);
        AnsiConsole.Write(formPanel);
        AnsiConsole.Write(statusPanel);
        AnsiConsole.MarkupLine("[dim]  video path can be quoted • fps 1-60 • provider auto-detects from model • base-url for openrouter/ollama[/]");
        if (_log.Count > 0) AnsiConsole.Write(BuildLivePanel(_log.Last()));

        // Erase leftover lines from previous taller frame
        try { Console.Write("\x1b[J"); } catch { }
    }

    private string GetFieldValue(int idx) => idx switch
    {
        0 => string.IsNullOrWhiteSpace(_state.VideoPath) ? "" : _state.VideoPath,
        1 => _state.Fps.ToString(),
        2 => _state.Provider,
        3 => _state.Model,
        4 => string.IsNullOrWhiteSpace(_state.ApiKey) ? $"env:{ProbeEnvKey()}" : new string('•', Math.Min(12, _state.ApiKey.Length)),
        5 => _state.BaseUrl ?? "",
        6 => _state.Output,
        _ => ""
    };

    private string ProbeEnvKey()
    {
        try
        {
            var prov = ProviderFactory.Resolve(_state.Provider == "auto" ? null : _state.Provider, _state.Model);
            var k = ProviderFactory.ResolveApiKey(prov, _state.ApiKey);
            return k == null ? "not set" : "set";
        }
        catch { return "—"; }
    }

    private sealed class TuiState
    {
        public string? VideoPath { get; set; }
        public int Fps { get; set; } = 15;
        public string Provider { get; set; } = "auto";
        public string Model { get; set; } = "gemini-2.5-flash";
        public string? ApiKey { get; set; }
        public string? BaseUrl { get; set; }
        public string Output { get; set; } = "scene_context.md";
    }
}
