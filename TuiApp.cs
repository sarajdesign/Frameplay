using System.Runtime.InteropServices;
using Spectre.Console;
using Frameplay.Providers;
using Panel = Spectre.Console.Panel;
using Color = Spectre.Console.Color;

namespace Frameplay;

internal sealed class TuiApp
{
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);
    [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [DllImport("shell32.dll")] static extern void DragAcceptFiles(IntPtr hWnd, bool fAccept);
    const int STD_INPUT_HANDLE = -10;
    const int STD_OUTPUT_HANDLE = -11;
    const uint ENABLE_PROCESSED_INPUT = 0x0001;
    const uint ENABLE_LINE_INPUT = 0x0002;
    const uint ENABLE_ECHO_INPUT = 0x0004;
    const uint ENABLE_WINDOW_INPUT = 0x0008;
    const uint ENABLE_MOUSE_INPUT = 0x0010;
    const uint ENABLE_EXTENDED_FLAGS = 0x0080;
    const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;
    const uint ENABLE_VIRTUAL_TERMINAL_INPUT = 0x0200;

    private readonly TuiState _state = new();
    private int _active = 0;
    private string? _status = null;
    private bool _isError = false;
    private readonly List<string> _log = new();
    private string _dropBuffer = "";
    private DateTime _lastDropChar = DateTime.MinValue;
    private List<string>? _dynamicModels = null;
    private Dictionary<string, (bool ok, string detail)>? _modelProbe = null;
    private string? _modelFetchStatus = null;
    private int _prevWidth = 0;
    private int _prevHeight = 0;
    private bool _logCollapsed = true;
    private int _logScrollOffset = 0;

    // Providers as requested: gemini, openai, anthropic, custom
    private readonly string[] _providerOptions = ["gemini", "openai", "anthropic", "custom"];
    private readonly Dictionary<string, string[]> _fallbackModels = new()
    {
        ["gemini"] = ["gemini-2.5-flash", "gemini-2.5-pro", "gemini-1.5-pro", "gemini-1.5-flash"],
        ["openai"] = ["gpt-4o", "gpt-4o-mini", "gpt-4-turbo", "o1", "o1-mini"],
        ["anthropic"] = ["claude-3-5-sonnet-20241022", "claude-3-5-haiku-20241022", "claude-3-opus-20240229"],
        ["custom"] = ["gpt-4o", "llava", "qwen2-vl", "custom-vision"],
    };
    private static Color Accent => new Color(232, 208, 101);
    private static Color Muted => new Color(147, 141, 114);
    private static Color DarkBg => new Color(62, 59, 43);

    // TEG preview state (Phase 4)
    private string? _tegSummary = null;
    private List<string> _tegShots = new();
    private List<string> _tegEvents = new();
    private List<string> _tegWarnings = new();
    private int _tegAssetCount = 0;

    private string[] CurrentFields
    {
        get
        {
            return ["Video", "FPS (c/s)", "TEG Passes", "Keyframe Budget", "Hard Limit", "Hard Cut Thr", "Gradual Thr", "Provider", "  ↳ API Key", "  ↳ Base URL", "Model", "Output", "Drop MP4", "Logs"];
        }
    }
    private bool IsRunActive => _active == CurrentFields.Length;
    private bool IsSubField(int idx) => idx == 8 || idx == 9;

    public async Task<int> RunAsync()
    {
        var cfg = ConfigStore.Load();
        _state.Output = cfg.Output ?? "scene_context.md";
        _state.Fps = cfg.Fps ?? 0;
        _state.TegPasses = cfg.TegPasses ?? 2;
        _state.KeyframeBudget = cfg.KeyframeBudget ?? 0;
        _state.HardKeyframeLimit = cfg.HardKeyframeLimit ?? 0;
        _state.HardCutThreshold = cfg.HardCutThreshold ?? 0.35;
        _state.GradualChangeThreshold = cfg.GradualChangeThreshold ?? 0.12;
        _state.Provider = !string.IsNullOrWhiteSpace(cfg.Provider) && _fallbackModels.ContainsKey(cfg.Provider) ? cfg.Provider : "gemini";
        _state.Model = !string.IsNullOrWhiteSpace(cfg.Model) ? cfg.Model : "gemini-2.5-flash";
        if (!string.IsNullOrWhiteSpace(cfg.BaseUrl)) _state.BaseUrl = cfg.BaseUrl;
        if (!string.IsNullOrWhiteSpace(cfg.Video)) _state.VideoPath = cfg.Video;
        var savedKey = ConfigStore.GetApiKey(_state.Provider);
        if (!string.IsNullOrWhiteSpace(savedKey))
        {
            _state.ApiKey = savedKey;
            _status = $"Loaded saved API key for {_state.Provider} ({savedKey[..Math.Min(4, savedKey.Length)]}****)";
            _isError = false;
        }
        if (_fallbackModels.TryGetValue(_state.Provider, out var _arr) && !_arr.Contains(_state.Model))
            _state.Model = _arr[0];

        var prevCursorVisible = Console.CursorVisible;
        var prevTreatCtrlC = Console.TreatControlCAsInput;
        uint prevMode = 0;
        IntPtr hIn = IntPtr.Zero;
        bool modeSaved = false;

        uint prevOutMode = 0;
        IntPtr hOut = IntPtr.Zero;
        bool outModeSaved = false;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                hIn = GetStdHandle(STD_INPUT_HANDLE);
                if (GetConsoleMode(hIn, out prevMode))
                {
                    modeSaved = true;
                    // Do NOT enable VIRTUAL_TERMINAL_INPUT — it makes arrows send \x1b[A etc.
                    // which we then mis-capture as "[A" in drop buffer (Image 1). Keep ReadKey as ConsoleKey.
                    uint newMode = (prevMode & ~(ENABLE_PROCESSED_INPUT | ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT))
                                   | ENABLE_WINDOW_INPUT | ENABLE_MOUSE_INPUT | ENABLE_EXTENDED_FLAGS;
                    SetConsoleMode(hIn, newMode);
                }
                hOut = GetStdHandle(STD_OUTPUT_HANDLE);
                if (GetConsoleMode(hOut, out prevOutMode))
                {
                    outModeSaved = true;
                    SetConsoleMode(hOut, prevOutMode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
                }
            }
            catch { }
        }

        Console.CursorVisible = false;
        Console.TreatControlCAsInput = true;
        EnterAltBuffer();
        _prevWidth = Console.WindowWidth;
        _prevHeight = Console.WindowHeight;
        try
        {
            while (true)
            {
                Render();

                // Responsive: poll for resize or key with timeout
                ConsoleKeyInfo key = default;
                bool hasKey = false;
                var deadline = DateTime.Now.AddMilliseconds(150);
                while (DateTime.Now < deadline)
                {
                    if (Console.KeyAvailable)
                    {
                        key = Console.ReadKey(intercept: true);
                        hasKey = true;
                        break;
                    }
                    // Check resize
                    if (Console.WindowWidth != _prevWidth || Console.WindowHeight != _prevHeight)
                    {
                        _prevWidth = Console.WindowWidth;
                        _prevHeight = Console.WindowHeight;
                        Render();
                    }
                    Thread.Sleep(30);
                }
                if (!hasKey)
                {
                    // Timeout — loop to re-check resize, no beep
                    continue;
                }

                if (key.Key == ConsoleKey.Escape)
                    return 0;

                if (key is { Key: ConsoleKey.Enter, Modifiers: ConsoleModifiers.Control } or { Key: ConsoleKey.F5 })
                {
                    _dropBuffer = "";
                    await ExecutePipelineAsync();
                    continue;
                }

                int totalFields = CurrentFields.Length + 1; // + Run
                switch (key.Key)
                {
                    case ConsoleKey.Tab:
                        _dropBuffer = "";
                        _active = key.Modifiers.HasFlag(ConsoleModifiers.Shift)
                            ? (_active - 1 + totalFields) % totalFields
                            : (_active + 1) % totalFields;
                        break;
                    case ConsoleKey.UpArrow:
                        if (!IsRunActive && _active < CurrentFields.Length && CurrentFields[_active] == "Logs" && !_logCollapsed)
                        {
                            if (_logScrollOffset > 0) _logScrollOffset--;
                            break;
                        }
                        _dropBuffer = "";
                        _active = (_active - 1 + totalFields) % totalFields;
                        break;
                    case ConsoleKey.DownArrow:
                        if (!IsRunActive && _active < CurrentFields.Length && CurrentFields[_active] == "Logs" && !_logCollapsed)
                        {
                            _logScrollOffset++;
                            break;
                        }
                        _dropBuffer = "";
                        _active = (_active + 1) % totalFields;
                        break;
                    case ConsoleKey.Enter:
                        _dropBuffer = "";
                        if (IsRunActive)
                        {
                            await ExecutePipelineAsync();
                            break;
                        }
                        LeaveAltBuffer();
                        Console.CursorVisible = true;
                        await EditFieldAsync(_active);
                        Console.CursorVisible = false;
                        EnterAltBuffer();
                        break;
                    case ConsoleKey.Backspace:
                        if (_dropBuffer.Length > 0) _dropBuffer = _dropBuffer[..^1];
                        break;
                    default:
                        if (key.KeyChar != '\0' && !char.IsControl(key.KeyChar))
                        {
                            if ((DateTime.Now - _lastDropChar).TotalSeconds > 2) _dropBuffer = "";
                            _lastDropChar = DateTime.Now;
                            _dropBuffer += key.KeyChar;
                            var candidate = ExtractMp4Path(_dropBuffer);
                            if (candidate != null && File.Exists(candidate))
                            {
                                _state.VideoPath = candidate;
                                _status = $"Dropped: {Path.GetFileName(candidate)}";
                                _isError = false;
                                _dropBuffer = "";
                            }
                            else if (_dropBuffer.Length > 300)
                                _dropBuffer = _dropBuffer[^300..];
                        }
                        break;
                }
            }
        }
        finally
        {
            LeaveAltBuffer();
            Console.CursorVisible = prevCursorVisible;
            Console.TreatControlCAsInput = prevTreatCtrlC;
            if (modeSaved) try { SetConsoleMode(hIn, prevMode); } catch { }
            if (outModeSaved) try { SetConsoleMode(hOut, prevOutMode); } catch { }
            Console.WriteLine();
        }
    }

    private static string? ExtractMp4Path(string s)
    {
        s = s.Trim();
        var trimmed = s.Trim('"').Trim('\'').Trim();
        if (File.Exists(trimmed) && trimmed.ToLowerInvariant().EndsWith(".mp4")) return trimmed;
        var lower = trimmed.ToLowerInvariant();
        var idx = lower.LastIndexOf(".mp4");
        if (idx < 0) return null;
        int start = trimmed.LastIndexOf('"', idx);
        if (start < 0) start = trimmed.LastIndexOf('\'', idx);
        if (start < 0) start = trimmed.LastIndexOf(' ', idx);
        if (start < 0) start = 0; else start++;
        var candidate = trimmed[start..(idx + 4)].Trim().Trim('"').Trim('\'');
        if (File.Exists(candidate)) return candidate;
        var lastSpace = trimmed.LastIndexOf(' ', idx);
        if (lastSpace >= 0)
        {
            var alt = trimmed[(lastSpace + 1)..(idx + 4)].Trim('"').Trim('\'');
            if (File.Exists(alt)) return alt;
        }
        return null;
    }

    private static void EnterAltBuffer()
    {
        try { Console.Write("\x1b[?1049h"); } catch { }
        try { AnsiConsole.Console.Cursor.Hide(); } catch { }
        try { Console.Clear(); } catch { }
        // Enable drop — Windows Terminal will paste path instead of showing prohibition (Image 3)
        try { DragAcceptFiles(GetConsoleWindow(), true); } catch { }
    }

    private static void LeaveAltBuffer()
    {
        try { DragAcceptFiles(GetConsoleWindow(), false); } catch { }
        try { Console.Write("\x1b[?1049l"); } catch { }
        try { AnsiConsole.Console.Cursor.Show(); } catch { }
    }

    private static string? BrowseMp4Dialog()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string? result = null;
        var t = new Thread(() =>
        {
            try
            {
                using var dlg = new System.Windows.Forms.OpenFileDialog
                {
                    Filter = "MP4 Video (*.mp4)|*.mp4|All Files (*.*)|*.*",
                    Title = "Select MP4 prototype",
                    CheckFileExists = true,
                    Multiselect = false,
                    RestoreDirectory = true
                };
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    result = dlg.FileName;
            }
            catch { }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        return result;
    }

    private async Task EditFieldAsync(int idx)
    {
        var fieldName = CurrentFields[idx];
        AnsiConsole.Clear();
        try
        {
            if (fieldName == "Video")
            {
                var picked = BrowseMp4Dialog();
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    _state.VideoPath = picked;
                    if (AnsiConsole.Confirm($"Save Video path '{Path.GetFileName(picked)}' persistently?", defaultValue: false))
                    {
                        var c = ConfigStore.Load(); c.Video = picked; ConfigStore.Save(c);
                        _status = $"Selected: {Path.GetFileName(picked)} — saved";
                    }
                    else _status = $"Selected: {Path.GetFileName(picked)} (session)";
                    _isError = false;
                }
                else
                {
                    var path = PromptText("Video path", _state.VideoPath ?? "", "e.g. ./prototype.mp4 — tip: drop zone also accepts Explorer");
                    if (path != null)
                    {
                        var trimmed = path.Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(trimmed) && File.Exists(trimmed))
                        {
                            _state.VideoPath = trimmed;
                            if (AnsiConsole.Confirm($"Save Video path persistently?", defaultValue: false))
                            {
                                var c2 = ConfigStore.Load(); c2.Video = trimmed; ConfigStore.Save(c2);
                                _status = $"Video set: {Path.GetFileName(trimmed)} — saved";
                            }
                            else _status = $"Video set: {Path.GetFileName(trimmed)} (session)";
                            _isError = false;
                        }
                        else if (!string.IsNullOrWhiteSpace(trimmed))
                        {
                            _status = $"File not found: {trimmed}";
                            _isError = true;
                        }
                    }
                }
            }
            else if (fieldName.Contains("FPS"))
            {
                var fpsStr = PromptText("FPS (c/s) 0=native 1-60 (TEG coarse, 0=native full FPS)", _state.Fps.ToString(), "e.g. 0 (native) or 4");
                if (int.TryParse(fpsStr, out var fps) && fps is >= 0 and <= 60)
                {
                    _state.Fps = fps;
                    var label = fps == 0 ? "Native" : $"{fps} c/s";
                    if (AnsiConsole.Confirm($"Save FPS={label} persistently?", defaultValue: false))
                    {
                        var c = ConfigStore.Load(); c.Fps = fps; ConfigStore.Save(c);
                        _status = $"FPS set to {label} — saved";
                    }
                    else _status = $"FPS set to {label} (session)";
                    _isError = false;
                }
                else if (fpsStr != null) { _status = "FPS must be 0-60 (0=native)"; _isError = true; }
            }
            else if (fieldName == "TEG Passes")
            {
                var s = PromptText("TEG Passes (1-5, 2=verify default)", _state.TegPasses.ToString(), "e.g. 2");
                if (int.TryParse(s, out var v) && v is >= 1 and <= 5)
                {
                    _state.TegPasses = v;
                    if (AnsiConsole.Confirm($"Save Passes={v} persistently?", defaultValue: false))
                    {
                        var c = ConfigStore.Load(); c.TegPasses = v; ConfigStore.Save(c);
                        _status = $"Passes set to {v} — saved";
                    }
                    else _status = $"Passes set to {v} (session)";
                    _isError = false;
                }
                else if (s != null) { _status = "Passes must be 1-5"; _isError = true; }
            }
            else if (fieldName == "Keyframe Budget")
            {
                var bStr = PromptText("Keyframe Budget (0=disabled, 5-200 soft)", _state.KeyframeBudget.ToString(), "e.g. 0 (unlimited) or 40");
                if (int.TryParse(bStr, out var b) && b is >= 0 and <= 200)
                {
                    _state.KeyframeBudget = b;
                    var label = b==0 ? "Disabled" : $"{b} soft";
                    if (AnsiConsole.Confirm($"Save Budget={label} persistently?", defaultValue: false))
                    {
                        var c = ConfigStore.Load(); c.KeyframeBudget = b; ConfigStore.Save(c);
                        _status = $"Budget set to {label} — saved";
                    }
                    else _status = $"Budget set to {label} (session)";
                    _isError = false;
                }
                else if (bStr != null) { _status = "Budget must be 0-200 (0=disabled)"; _isError = true; }
            }
            else if (fieldName == "Hard Limit")
            {
                var s = PromptText("Hard Limit (0=disabled, 10-500)", _state.HardKeyframeLimit.ToString(), "e.g. 0 (unlimited) or 100");
                if (int.TryParse(s, out var v) && v is >= 0 and <= 500)
                {
                    _state.HardKeyframeLimit = v;
                    var label = v==0 ? "Disabled" : $"{v} hard";
                    if (AnsiConsole.Confirm($"Save Hard={label} persistently?", defaultValue: false))
                    {
                        var c = ConfigStore.Load(); c.HardKeyframeLimit = v; ConfigStore.Save(c);
                        _status = $"Hard set to {label} — saved";
                    }
                    else _status = $"Hard set to {label} (session)";
                    _isError = false;
                }
                else if (s != null) { _status = "Hard must be 0-500 (0=disabled)"; _isError = true; }
            }
            else if (fieldName == "Provider")
            {
                var p = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title("Select [cyan]provider[/]")
                        .AddChoices(_providerOptions)
                        .HighlightStyle(new Style(Color.Cyan1)));
                _state.Provider = p;
                if (AnsiConsole.Confirm($"Save Provider '{p}' persistently?", defaultValue: true))
                {
                    var _cfg = ConfigStore.Load(); _cfg.Provider = p; ConfigStore.Save(_cfg);
                    _status = $"Provider {p} — saved";
                }
                else _status = $"Provider set to {p} — session";
                var _savedForProv = ConfigStore.GetApiKey(p);
                if (!string.IsNullOrWhiteSpace(_savedForProv))
                {
                    _state.ApiKey = _savedForProv;
                    _status += $" — loaded saved key {_savedForProv[..Math.Min(4, _savedForProv.Length)]}****";
                    _isError = false;
                }
                if (_fallbackModels.TryGetValue(p, out var arr) && !arr.Contains(_state.Model))
                    _state.Model = arr[0];
                _dynamicModels = null;
                _modelFetchStatus = null;
            }
            else if (fieldName.Contains("API Key"))
            {
                var k = AnsiConsole.Prompt(
                    new TextPrompt<string>("API key (leave empty to use env/clear saved)")
                        .PromptStyle("grey")
                        .AllowEmpty()
                        .Secret());
                if (string.IsNullOrWhiteSpace(k))
                {
                    var hadSaved = ConfigStore.GetApiKey(_state.Provider) != null;
                    _state.ApiKey = null;
                    if (hadSaved)
                    {
                        var doClear = AnsiConsole.Confirm($"Remove saved API key for '{_state.Provider}' at {ConfigStore.ConfigPath}?", defaultValue: true);
                        if (doClear)
                        {
                            ConfigStore.ClearApiKey(_state.Provider);
                            _status = "API key cleared — saved key removed";
                        }
                        else _status = "API key cleared for session — saved key kept";
                    }
                    else _status = "API key cleared — using env";
                    _isError = false;
                }
                else
                {
                    _state.ApiKey = k.Trim();
                    var shown = _state.ApiKey.Length <= 4 ? new string('*', _state.ApiKey.Length) : _state.ApiKey[..4] + new string('*', Math.Min(12, _state.ApiKey.Length - 4));
                    // Offer to persist
                    var save = AnsiConsole.Confirm($"Save API key for '{_state.Provider}' persistently to {ConfigStore.ConfigPath}?", defaultValue: true);
                    if (save)
                    {
                        ConfigStore.SetApiKey(_state.Provider, _state.ApiKey);
                        _status = $"API key saved {shown} ({_state.ApiKey.Length} chars) — persisted to config ✓";
                    }
                    else
                    {
                        _status = $"API key set {shown} ({_state.ApiKey.Length} chars) — session only — validating…";
                    }
                    _isError = false;
                    var (ok, msg, models) = await ProviderFactory.ValidateAndListModelsAsync(_state.Provider, _state.ApiKey, _state.BaseUrl);
                    if (ok)
                    {
                        _status = save ? $"{msg} — saved" : msg;
                        _isError = false;
                        if (models != null && models.Count > 0)
                        {
                            _dynamicModels = models;
                            _modelProbe = null;
                            _modelFetchStatus = $"{models.Count} models loaded";
                            _status = save ? $"{msg} — saved" : msg;
                        }
                    }
                    else
                    {
                        _status = $"API check failed: {msg}";
                        _isError = true;
                    }
                }
            }
            else if (fieldName.Contains("Base URL"))
            {
                var u = PromptText("Base URL (empty = default)", _state.BaseUrl ?? "", "e.g. http://localhost:11434 (custom) or https://api.openai.com");
                var newBase = string.IsNullOrWhiteSpace(u) ? null : u.Trim();
                if (AnsiConsole.Confirm($"Save Base URL '{(newBase ?? "(default)")}' persistently?", defaultValue: false))
                {
                    _state.BaseUrl = newBase;
                    var _cfg2 = ConfigStore.Load(); _cfg2.BaseUrl = newBase; ConfigStore.Save(_cfg2);
                    _status = string.IsNullOrWhiteSpace(newBase) ? "Base URL cleared — saved" : $"Base URL set to {newBase} — saved";
                }
                else
                {
                    _state.BaseUrl = newBase;
                    _status = string.IsNullOrWhiteSpace(newBase) ? "Base URL cleared (session)" : $"Base URL set to {newBase} (session)";
                }
                _isError = false;
                _dynamicModels = null;
            }
            else if (fieldName == "Model")
            {
                // Dynamic fetch if we have a key
                var key = ProviderFactory.ResolveApiKey(ProviderFactory.Resolve(_state.Provider, _state.Model), _state.ApiKey);
                List<string>? models = _dynamicModels;
                if (models == null && !string.IsNullOrWhiteSpace(key))
                {
                    AnsiConsole.MarkupLine("[dim]Fetching models from API…[/]");
                    var (ok, msg, fetched) = await ProviderFactory.ValidateAndListModelsAsync(_state.Provider, key!, _state.BaseUrl);
                    if (ok && fetched != null && fetched.Count > 0)
                    {
                        models = fetched;
                        _dynamicModels = models;
                        _modelFetchStatus = msg;
                    }
                    else
                    {
                        _modelFetchStatus = ok ? msg : $"fetch failed: {msg} — using fallback";
                    }
                }
                IEnumerable<string> fallbackChoices = _fallbackModels.TryGetValue(_state.Provider, out var arr) ? arr : _fallbackModels["custom"];
                IEnumerable<string> choices = models ?? fallbackChoices;
                var all = choices.Concat(new[] { "<custom>" }).ToArray();
                var sel = AnsiConsole.Prompt(
                    new SelectionPrompt<string>()
                        .Title($"Select [cyan]model[/] for [grey]{_state.Provider}[/] {(models != null ? "[green]● live[/]" : "[dim]fallback[/]")}")
                        .AddChoices(all)
                        .HighlightStyle(new Style(Color.Cyan1)));
                if (sel == "<custom>")
                {
                    var custom = PromptText("Custom model id", _state.Model, "e.g. my-vision-model");
                    if (!string.IsNullOrWhiteSpace(custom)) _state.Model = custom.Trim();
                }
                else _state.Model = sel;
                if (AnsiConsole.Confirm($"Save Model '{_state.Model}' persistently?", defaultValue: false))
                {
                    var c = ConfigStore.Load(); c.Model = _state.Model; c.Provider = _state.Provider; ConfigStore.Save(c);
                    _status = $"Model set to {_state.Model} {(models != null ? "(from API)" : "")} — saved";
                }
                else _status = $"Model set to {_state.Model} {(models != null ? "(from API)" : "")} (session)";
                _isError = false;
            }
            else if (fieldName == "Output")
            {
                var o = PromptText("Output file", _state.Output, "e.g. scene_context.md");
                if (!string.IsNullOrWhiteSpace(o))
                {
                    var newOut = o.Trim();
                    if (AnsiConsole.Confirm($"Save Output '{newOut}' persistently?", defaultValue: false))
                    {
                        _state.Output = newOut;
                        var _cfg3 = ConfigStore.Load(); _cfg3.Output = newOut; ConfigStore.Save(_cfg3);
                        _status = $"Output set to {newOut} — saved";
                    }
                    else
                    {
                        _state.Output = newOut;
                        _status = $"Output set to {newOut} (session)";
                    }
                    _isError = false;
                }
            }
            else if (fieldName == "Logs")
            {
                _logCollapsed = !_logCollapsed;
                _logScrollOffset = 0;
                _status = _logCollapsed ? "Logs collapsed" : "Logs expanded — Up/Down to scroll, Enter to collapse";
                _isError = false;
            }
            else if (fieldName.Contains("Drop MP4"))
            {
                var picked = BrowseMp4Dialog();
                if (!string.IsNullOrWhiteSpace(picked))
                {
                    _state.VideoPath = picked;
                    _status = $"Dropped: {Path.GetFileName(picked)}";
                    _isError = false;
                }
                else
                {
                    AnsiConsole.MarkupLine("[dim]Browse cancelled — you can type path below.[/]");
                    var path = PromptText("MP4 path", _state.VideoPath ?? "", "C:\\Videos\\prototype.mp4");
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        var trimmed = path.Trim().Trim('"');
                        if (File.Exists(trimmed))
                        {
                            _state.VideoPath = trimmed;
                            _status = $"Video set: {Path.GetFileName(trimmed)}";
                            _isError = false;
                        }
                        else
                        {
                            _status = $"File not found: {trimmed}";
                            _isError = true;
                        }
                    }
                }
            }
            else if (fieldName.Contains("Run"))
            {
                await ExecutePipelineAsync();
            }
        }
        finally
        {
            AnsiConsole.Clear();
        }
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
            _status = $"Video not found: {_state.VideoPath} — set Video or Drop MP4 first";
            _isError = true;
            return;
        }

        IVisionProvider provider;
        try { provider = ProviderFactory.Resolve(_state.Provider, _state.Model); }
        catch (Exception ex) { _status = ex.Message; _isError = true; return; }

        var key = ProviderFactory.ResolveApiKey(provider, _state.ApiKey);
        if (string.IsNullOrWhiteSpace(key))
        {
            _status = $"{provider.Name} needs key — set {string.Join("/", provider.SupportedEnvVars)} or fill API Key";
            _isError = true;
            if (_state.BaseUrl?.Contains("localhost") == true)
                _log.Add("hint: for custom local use --api-key any");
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
                        var fpsLabel = _state.Fps == 0 ? "Native" : $"{_state.Fps} c/s";
                        Update($"Provider: {provider.Name}  Model: {_state.Model}  FPS: {fpsLabel} (TEG local native, LLM only keyframes)");
                        Update($"TEG — MP4→Temporal Evidence Graph… (Python PyAV/OpenCV, local {fpsLabel})");
                        var teg = await TegExtractor.ExtractAsync(_state.VideoPath!, _state.Fps);
                        var frames = teg.Frames;
                        try
                        {
                            var gid = teg.Graph.TryGetProperty("graph_id", out var ge) ? ge.GetString() : "?";
                            var nodes = teg.Graph.TryGetProperty("nodes", out var ne) ? ne.GetArrayLength() : 0;
                            var assets = teg.AssetCount;
                            Update($"TEG {gid} — {assets} keyframes, graph {nodes} nodes");
                            _tegSummary = $"{gid} · {assets} kf · {nodes} nodes";
                            _tegShots.Clear(); _tegEvents.Clear(); _tegWarnings.Clear(); _tegAssetCount = assets;
                            if (teg.Graph.TryGetProperty("nodes", out var nds))
                            {
                                foreach (var n in nds.EnumerateArray())
                                {
                                    if (n.TryGetProperty("type", out var t) && t.GetString()=="shot")
                                    {
                                        var tm = n.GetProperty("time");
                                        _tegShots.Add($"{n.GetProperty("id").GetString()} [{tm.GetProperty("start_s").GetDouble():0.00}-{tm.GetProperty("end_s").GetDouble():0.00}]");
                                    }
                                    else if (t.GetString()=="event_candidate")
                                    {
                                        _tegEvents.Add($"{n.GetProperty("id").GetString()} {n.GetProperty("event_kind").GetString()} [{n.GetProperty("time").GetProperty("start_s").GetDouble():0.00}-{n.GetProperty("time").GetProperty("end_s").GetDouble():0.00}]");
                                    }
                                }
                            }
                            if (teg.Graph.TryGetProperty("coverage", out var cov) && cov.TryGetProperty("warnings", out var warns))
                            {
                                foreach (var w in warns.EnumerateArray())
                                    _tegWarnings.Add($"{w.GetProperty("code").GetString()}: {w.GetProperty("message").GetString()}");
                            }
                        }
                        catch { }
                        Update($"Extracted {frames.Count} keyframes (TEG)");
                        var graphJsonForLlm = teg.Graph.GetRawText();
                        Update($"Dispatching {frames.Count} keyframes + TEG graph ({graphJsonForLlm.Length} chars) to {provider.Name}/{_state.Model}…");
                        var (script, promptTokens, completionTokens) = await provider.GenerateDirectorScriptWithMetricsAsync(frames, _state.Model, key!, _state.BaseUrl, graphJsonForLlm);
                        Update($"Tokens: prompt {promptTokens} → completion {completionTokens} (total {promptTokens+completionTokens})");
                        // Append token footer for later optimization
                        script += $"\n\n<!-- TEG tokens: prompt {promptTokens} completion {completionTokens} total {promptTokens+completionTokens} graph {graphJsonForLlm.Length} chars -->";
                        await File.WriteAllTextAsync(_state.Output, script);
                        Update($"Saved → {_state.Output}  ({script.Length} chars)  Tokens {promptTokens}/{completionTokens}");
                        _status = $"Success — {_state.Output}";
                        _isError = false;
                        // Auto-open transcript.md / output in default app (Windows explorer / VS Code, etc.)
                        try
                        {
                            var fullPath = Path.GetFullPath(_state.Output);
                            var psi = new System.Diagnostics.ProcessStartInfo { FileName = fullPath, UseShellExecute = true };
                            System.Diagnostics.Process.Start(psi);
                            Update($"Opened {Path.GetFileName(fullPath)}");
                        }
                        catch (Exception ex)
                        {
                            Update($"Auto-open failed: {ex.Message}");
                        }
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
        grid.AddRow(new Markup($"[{(_isError ? "red" : "#E8D065")}]{Markup.Escape(lastMsg)}[/]"));
        return new Panel(grid)
            .Header(" [#E8D065]frameplay[/] — run log ", Justify.Left)
            .BorderColor(Muted)
            .RoundedBorder()
            .Expand();
    }

    private static string TruncateMiddle(string s, int maxLen)
    {
        if (string.IsNullOrEmpty(s) || maxLen <= 0 || s.Length <= maxLen) return s;
        if (maxLen <= 3) return s[..maxLen];
        int keep = maxLen - 3;
        int front = keep / 2;
        int back = keep - front;
        return s[..front] + "..." + s[^back..];
    }

    // Ensure window is at least as wide as the art + chrome — fixes Image 1 clip
    private void EnsureMinWidth(int requiredWidth)
    {
        try
        {
            int curW = Console.WindowWidth;
            int curH = Console.WindowHeight;
            int bufW = Console.BufferWidth;
            int targetW = Math.Max(curW, requiredWidth);
            // Buffer must be >= window
            if (bufW < targetW)
            {
                try { Console.BufferWidth = targetW; } catch { }
            }
            if (curW < targetW)
            {
                try { Console.SetWindowSize(targetW, curH); } catch { try { Console.WindowWidth = targetW; } catch { } }
            }
        }
        catch { }
    }

    private void Render()
    {
        int winW = 0;
        try { winW = Console.WindowWidth; } catch { winW = 80; }
        if (winW < 20) winW = 80;

        // Load art first to compute required width
        string[] artLines;
        try
        {
            var artPath = Path.Combine(AppContext.BaseDirectory, "ART.txt");
            if (!File.Exists(artPath)) artPath = Path.Combine(Directory.GetCurrentDirectory(), "ART.txt");
            artLines = File.Exists(artPath) ? File.ReadAllLines(artPath) : Array.Empty<string>();
            artLines = artLines.Where(l => l.Trim().Length > 0).Take(7).ToArray();
            if (artLines.Length == 0) throw new Exception("no art");
        }
        catch
        {
            artLines = new[] { "FRAMEPLAY" };
        }
        int artWidth = artLines.Max(l => l.TrimEnd().Length);
        int requiredWidth = artWidth + 6; // + borders/padding
        if (requiredWidth < 80) requiredWidth = 80;
        if (requiredWidth > 200) requiredWidth = 200;
        EnsureMinWidth(requiredWidth);
        try { winW = Console.WindowWidth; } catch { }
        // Fallback to plain text if window still too narrow (e.g., VS Code terminal, small screen)
        bool usePlainHeader = winW < requiredWidth;
        if (usePlainHeader)
        {
            artLines = new[] { "FRAMEPLAY" };
            // Don't force winW to requiredWidth — keep actual window width for plain header
        }
        else if (winW < requiredWidth) winW = requiredWidth;

        int panelWidth = usePlainHeader
            ? Math.Max(40, Math.Min(winW - 1, 120))
            : Math.Max(requiredWidth, Math.Min(winW - 1, 200));
        int maxValueWidth = Math.Max(20, panelWidth - 28);

        try { Console.SetCursorPosition(0, 0); } catch { AnsiConsole.Clear(); }

        var headerContent = artLines.Length == 1 && artLines[0] == "FRAMEPLAY"
            ? $"[#E8D065]FRAMEPLAY[/] [#938D72]— MP4 → Temporal Evidence Graph → LLM context • Python TEG (PyAV/OpenCV + Farneback) + vision LLM[/]"
            : string.Join("\n", artLines.Select(l => $"[#E8D065]{Markup.Escape(l.TrimEnd())}[/]")) + $"\n\n[#938D72]MP4 → Temporal Evidence Graph → LLM context • Python TEG (PyAV/OpenCV) + vision LLM[/]";
        var header = new Panel(new Markup(headerContent))
            .BorderColor(Muted).RoundedBorder().Expand();
        var form = new Grid(); form.AddColumn(); form.AddColumn();
        var fields = CurrentFields;
        for (int i = 0; i < fields.Length; i++)
        {
            var isActive = i == _active;
            var label = fields[i];
            var rawValue = GetFieldValue(i);
            var value = TruncateMiddle(rawValue, maxValueWidth);
            // Sub-fields indented
            var isSub = IsSubField(i);
            var prefix = isActive ? "[#E8D065]›[/] " : "  ";
            if (isSub) prefix = isActive ? "[#E8D065]  ↳ ›[/] " : "    ↳ ";
            var labelStyle = isActive ? "[#E8D065]" : isSub ? "[#938D72 dim]" : "[#938D72]";
            var display = isActive ? $"[black on #E8D065] {Markup.Escape(value)} [/]" : $"[white]{Markup.Escape(value)}[/]";
            if (string.IsNullOrWhiteSpace(value) && !isActive) display = "[dim]—[/]";
            // Run button special
            if (label.Contains("Run"))
            {
                var runLabel = isActive ? "[black on green] ▶ Run — generate scene_context.md [/]" : "[green]▶ Run[/]";
                var runValue = string.IsNullOrWhiteSpace(_state.VideoPath) || string.IsNullOrWhiteSpace(ProviderFactory.ResolveApiKey(ProviderFactory.Resolve(_state.Provider, _state.Model), _state.ApiKey))
                    ? "[dim](needs Video + API Key)[/]" : "[dim](ready)[/]";
                form.AddRow(new Markup($"{prefix}{runLabel}"), new Markup(runValue));
            }
            else
            {
                form.AddRow(new Markup($"{prefix}{labelStyle}{label}[/]"), new Markup(display));
            }
        }
        var formPanel = new Panel(form).Header(" [#938D72]configuration[/] ", Justify.Left).BorderColor(Muted).RoundedBorder().Expand();
        var statusText = _status == null
            ? "[#938D72]ready — Tab/↑↓ navigate • Enter edit • Ctrl+Enter/F5 or Run • Esc quit[/]"
            : _isError ? $"[red]{Markup.Escape(TruncateMiddle(_status, panelWidth - 4))}[/]" : $"[#E8D065]{Markup.Escape(TruncateMiddle(_status, panelWidth - 4))}[/]";
        if (_modelFetchStatus != null) statusText += $" [dim]| {Markup.Escape(TruncateMiddle(_modelFetchStatus, 30))}[/]";
        var statusPanel = new Panel(new Markup(statusText)).BorderColor(_isError ? Color.Red : Muted).RoundedBorder().Expand();

        var dropActive = !IsRunActive && _active < fields.Length && fields[_active].Contains("Drop");
        var dropValue = string.IsNullOrWhiteSpace(_state.VideoPath) ? "" : _state.VideoPath;
        var dropContent = string.IsNullOrWhiteSpace(dropValue)
            ? "[dim]Drag & drop an MP4 from Explorer onto this window[/]\n[dim]or press Enter to browse…[/]"
            : $"[white]{Markup.Escape(TruncateMiddle(dropValue, panelWidth - 8))}[/]\n[green]✓ ready[/] [dim]— drop another to replace • Enter to browse[/]";
        // Only show drop buffer if it looks like a path paste, not VT noise like "[A"
        if (!string.IsNullOrWhiteSpace(_dropBuffer) && (_dropBuffer.Contains(":") || _dropBuffer.Contains("\\") || _dropBuffer.Contains("/") || _dropBuffer.ToLowerInvariant().Contains(".mp4")))
            dropContent += $"\n[cyan]…{Markup.Escape(TruncateMiddle(_dropBuffer[^Math.Min(60, _dropBuffer.Length)..], 60))}[/]";
        var dropPanel = new Panel(new Markup(dropContent))
            .Header($" [{(dropActive ? "#E8D065" : "#938D72")}]drop MP4[/] {(dropActive ? "[#E8D065]◀[/]" : "")} ", Justify.Left)
            .BorderColor(dropActive ? Accent : Muted)
            .RoundedBorder()
            .Expand();

        // Run CTA — full-width own section below config
        var runActive = IsRunActive;
        var needsRunDeps = string.IsNullOrWhiteSpace(_state.VideoPath) || string.IsNullOrWhiteSpace(ProviderFactory.ResolveApiKey(ProviderFactory.Resolve(_state.Provider, _state.Model), _state.ApiKey));
        var runText = needsRunDeps ? "[dim](needs Video + API Key)[/]" : "[dim](ready — Enter to generate)[/]";
        var runPanel = new Panel(new Markup(runActive ? $"[black on #E8D065]  ▶  Run  —  generate  {Markup.Escape(_state.Output)}  [/]  {runText}" : $"[#E8D065]  ▶  Run  —  generate  {Markup.Escape(_state.Output)}[/]  {runText}"))
            .BorderColor(runActive ? Accent : Muted)
            .RoundedBorder()
            .Expand();

        AnsiConsole.Write(header);
        AnsiConsole.Write(formPanel);
        AnsiConsole.Write(runPanel);

        // TEG preview (Phase 4)
        if (_tegSummary != null)
        {
            var tegLines = new List<string>();
            tegLines.Add($"[white]{Markup.Escape(_tegSummary)}[/]  [dim]budget {_state.KeyframeBudget}  hard {_state.HardCutThreshold:0.00} gradual {_state.GradualChangeThreshold:0.00}[/]");
            if (_tegShots.Count > 0) tegLines.Add($"[grey]shots:[/] [white]{Markup.Escape(string.Join("  ", _tegShots.Take(6)))}[/]{(_tegShots.Count>6 ? $" [dim]+{_tegShots.Count-6} more[/]" : "")}");
            if (_tegEvents.Count > 0) tegLines.Add($"[grey]events:[/] [white]{Markup.Escape(string.Join("  ", _tegEvents.Take(5)))}[/]{(_tegEvents.Count>5 ? $" [dim]+{_tegEvents.Count-5} more[/]" : "")}");
            if (_tegWarnings.Count > 0) tegLines.Add($"[yellow]warnings:[/] [white]{Markup.Escape(string.Join(" | ", _tegWarnings))}[/]");
            else tegLines.Add($"[grey]warnings: none[/]");
            tegLines.Add($"[grey]keyframes:[/] [white]{_tegAssetCount} PNGs[/] [dim](%TEMP%\frameplay_teg_* retains full-res for LLM)[/]");
            var tegPanel = new Panel(new Markup(string.Join("\n", tegLines)))
                .Header(" [#E8D065]TEG preview[/] — Temporal Evidence Graph ", Justify.Left)
                .BorderColor(Accent)
                .RoundedBorder()
                .Expand();
            AnsiConsole.Write(tegPanel);
        }
        else
        {
            var tegEmpty = new Panel(new Markup("[dim]no TEG yet — Run to generate graph + keyframes (MP4→TEG)[/]"))
                .Header(" [#938D72]TEG preview[/] ", Justify.Left)
                .BorderColor(Muted)
                .RoundedBorder()
                .Expand();
            AnsiConsole.Write(tegEmpty);
        }
        AnsiConsole.Write(dropPanel);
        AnsiConsole.Write(statusPanel);

        // Logs — collapsible, scrollable, height-limited to prevent overflow flicker
        bool logsActive = _active < CurrentFields.Length && CurrentFields[_active] == "Logs";
        string logHeader = logsActive ? $" [#E8D065]logs[/] {( _logCollapsed ? "[dim](collapsed — Enter to expand)[/]" : "[#E8D065]● expanded — Up/Down scroll, Enter collapse[/]")}" : " [dim]logs[/] ";
        if (_log.Count > 0)
        {
            if (_logCollapsed)
            {
                var summary = new Panel(new Markup($"[dim]{_log.Count} lines — press Enter on Logs to expand[/] [grey]{Markup.Escape(TruncateMiddle(_log.Last(), panelWidth - 20))}[/]"))
                    .Header(logHeader, Justify.Left).BorderColor(logsActive ? Accent : Muted).RoundedBorder().Expand();
                AnsiConsole.Write(summary);
            }
            else
            {
                // Calculate available height: window height minus already rendered approx
                int winH = 0;
                try { winH = Console.WindowHeight; } catch { winH = 40; }
                if (winH < 10) winH = 40;
                int used = 14 + CurrentFields.Length; // header + form + run + drop + status + tip
                int avail = Math.Max(5, winH - used - 4);
                // Clamp scroll offset
                if (_logScrollOffset < 0) _logScrollOffset = 0;
                if (_logScrollOffset > Math.Max(0, _log.Count - avail)) _logScrollOffset = Math.Max(0, _log.Count - avail);
                var visible = _log.Skip(_logScrollOffset).Take(avail).ToList();
                var content = string.Join("\n", visible.Select(l => $"[grey]{Markup.Escape(TruncateMiddle(l, panelWidth - 4))}[/]"));
                if (visible.Count < _log.Count)
                    content += $"\n[dim]... {_log.Count - visible.Count} more — Up/Down scroll ({_logScrollOffset}/{_log.Count - avail})[/]";
                var logPanel = new Panel(new Markup(content))
                    .Header(logHeader, Justify.Left).BorderColor(logsActive ? Accent : Muted).RoundedBorder().Expand();
                AnsiConsole.Write(logPanel);
            }
        }
        else
        {
            var emptyLog = new Panel(new Markup("[dim]no logs — run to see output[/]"))
                .Header(logHeader, Justify.Left).BorderColor(logsActive ? Accent : Muted).RoundedBorder().Expand();
            AnsiConsole.Write(emptyLog);
        }

        var tip = "tip: Enter on Video/Drop opens picker • drop accepts paste • Model live • Logs: Enter collapse/expand";
        AnsiConsole.MarkupLine($"[dim]  {Markup.Escape(TruncateMiddle(tip, panelWidth - 4))}[/]");

        try { Console.Write("\x1b[J"); } catch { }
    }

    private static string GetDefaultBaseUrl(string provider) => provider.ToLowerInvariant() switch
    {
        "gemini" or "google" => "https://generativelanguage.googleapis.com",
        "anthropic" or "claude" => "https://api.anthropic.com",
        _ => "https://api.openai.com" // openai, custom, etc.
    };

    private string GetFieldValue(int idx)
    {
        var field = CurrentFields[idx];
        if (field == "Video") return string.IsNullOrWhiteSpace(_state.VideoPath) ? "" : _state.VideoPath;
        if (field.Contains("FPS")) return _state.Fps == 0 ? "Native (TEG, local full FPS)" : $"{_state.Fps} c/s (TEG)";
        if (field == "TEG Passes") return $"{_state.TegPasses} {( _state.TegPasses==1 ? "(single)" : _state.TegPasses==2 ? "(verify default)" : "(refine)")}";
        if (field == "Keyframe Budget") return _state.KeyframeBudget == 0 ? "Disabled (no cap)" : $"{_state.KeyframeBudget} soft";
        if (field == "Hard Limit") return _state.HardKeyframeLimit == 0 ? "Disabled (no cap)" : $"{_state.HardKeyframeLimit} hard";
        if (field.Contains("Hard Cut")) return _state.HardCutThreshold.ToString("0.00");
        if (field.Contains("Gradual")) return _state.GradualChangeThreshold.ToString("0.00");
        if (field == "Provider") return _state.Provider;
        if (field.Contains("API Key"))
        {
            var key = _state.ApiKey ?? ProviderFactory.ResolveApiKey(ProviderFactory.Resolve(_state.Provider, _state.Model), null);
            if (string.IsNullOrWhiteSpace(key)) return $"env:{ProbeEnvKey()}";
            if (key.Length <= 4) return new string('*', key.Length);
            return key[..4] + new string('*', Math.Min(12, key.Length - 4)) + $" ({key.Length} chars)";
        }
        if (field.Contains("Base URL"))
        {
            if (!string.IsNullOrWhiteSpace(_state.BaseUrl)) return _state.BaseUrl;
            return $"{GetDefaultBaseUrl(_state.Provider)} (default)";
        }
        if (field == "Model") return _state.Model;
        if (field == "Output") return _state.Output;
        if (field.Contains("Drop MP4")) return string.IsNullOrWhiteSpace(_state.VideoPath) ? "— drop here" : "✓ " + Path.GetFileName(_state.VideoPath);
        if (field.Contains("Run")) return "";
        return "";
    }

    private string ProbeEnvKey()
    {
        try
        {
            var prov = ProviderFactory.Resolve(_state.Provider, _state.Model);
            var k = ProviderFactory.ResolveApiKey(prov, _state.ApiKey);
            return k == null ? "not set" : "set";
        }
        catch { return "—"; }
    }

    private sealed class TuiState
    {
        public string? VideoPath { get; set; }
        public int Fps { get; set; } = 0;
        public int TegPasses { get; set; } = 2;
        public int KeyframeBudget { get; set; } = 0;
        public int HardKeyframeLimit { get; set; } = 0;
        public double HardCutThreshold { get; set; } = 0.35;
        public double GradualChangeThreshold { get; set; } = 0.12;
        public string Provider { get; set; } = "gemini";
        public string Model { get; set; } = "gemini-2.5-flash";
        public string? ApiKey { get; set; }
        public string? BaseUrl { get; set; }
        public string Output { get; set; } = "scene_context.md";
    }
}
