using System.Diagnostics;

namespace Frameplay;

/// <summary>
/// Hookable TS TUI addon host. Keeps frameplay.exe as single binary;
/// TS Ink frontend is optional and discovered at runtime.
/// Resolution order: --tui-addon path > FRAMEPLAY_TUI env > ./tui > ./frameplay-tui.exe > fallback to Spectre TuiApp.
/// </summary>
internal static class TuiAddonHost
{
    public static bool TryResolveAddon(string? explicitPath, out string addonPath, out string addonKind)
    {
        // Check explicit path first
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            if (TryClassify(explicitPath!, out var k)) { addonPath = explicitPath!; addonKind = k; return true; }
            addonPath = ""; addonKind = ""; return false;
        }

        // FRAMEPLAY_TUI env (path to .js or .exe or dir)
        var env = Environment.GetEnvironmentVariable("FRAMEPLAY_TUI");
        if (!string.IsNullOrWhiteSpace(env) && TryClassify(env!, out var ek)) { addonPath = env!; addonKind = ek; return true; }

        // Search known locations relative to exe and cwd
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "tui", "dist", "index.js"),
            Path.Combine(AppContext.BaseDirectory, "tui", "dist", "app.js"),
            Path.Combine(Directory.GetCurrentDirectory(), "tui", "dist", "index.js"),
            Path.Combine(Directory.GetCurrentDirectory(), "tui", "dist", "app.js"),
            Path.Combine(AppContext.BaseDirectory, "frameplay-tui.exe"),
            Path.Combine(AppContext.BaseDirectory, "frameplay-tui"),
            Path.Combine(Directory.GetCurrentDirectory(), "frameplay-tui.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "tui", "index.js"),
        };

        foreach (var c in candidates)
        {
            if (File.Exists(c) && TryClassify(c, out var k)) { addonPath = c; addonKind = k; return true; }
        }

        addonPath = ""; addonKind = ""; return false;
    }

    private static bool TryClassify(string path, out string kind)
    {
        if (path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)) { kind = "node"; return true; }
        if (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !path.Contains('.')) { kind = "exe"; return true; }
        kind = ""; return false;
    }

    public static async Task<int> LaunchAddonAsync(string addonPath, string addonKind, string? passthrough)
    {
        var exe = addonKind == "node" ? await ResolveNodeAsync() : addonPath;
        var args = addonKind == "node" ? $"\"{addonPath}\"" : "";

        // Pass backend exe path so TS addon can spawn headless runs via --json
        var backend = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "frameplay.exe");
        var envBackend = backend;

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = addonKind == "node" ? $"\"{addonPath}\" {passthrough ?? ""}".Trim() : passthrough ?? "",
            UseShellExecute = false,
        };
        // Inherit stdio so Ink can take over terminal
        if (addonKind == "node")
        {
            psi.Arguments = $"\"{addonPath}\"";
        }

        // If addon is .js, FileName is node, Arguments is path; if exe, FileName is addon itself
        if (addonKind == "node")
        {
            psi.FileName = exe;
            psi.Arguments = $"\"{addonPath}\"";
            if (!string.IsNullOrWhiteSpace(passthrough)) psi.Arguments += $" {passthrough}";
        }
        else
        {
            psi.FileName = addonPath;
            psi.Arguments = passthrough ?? "";
        }

        psi.Environment["FRAMEPLAY_BACKEND"] = envBackend;
        // Ensure child inherits console
        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
            await proc.WaitForExitAsync();
            return proc.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Failed to launch TUI addon '{addonPath}': {ex.Message}");
            return 127;
        }
    }

    private static async Task<string> ResolveNodeAsync()
    {
        var candidates = new[] { "node", "node.exe", "bun", "bun.exe" };
        foreach (var c in candidates)
        {
            try
            {
                var psi = new ProcessStartInfo { FileName = c, Arguments = "--version", RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                using var p = Process.Start(psi);
                if (p == null) continue;
                await p.WaitForExitAsync();
                if (p.ExitCode == 0) return c;
            }
            catch { }
        }
        return "node";
    }

    public static string AddonHelp => "TS addon searched at: --tui-addon <path> | $FRAMEPLAY_TUI | ./tui/dist/index.js | ./frameplay-tui(.exe) — falls back to built-in Spectre TUI if not found or node missing.";
}
