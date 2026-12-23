using System.Diagnostics;
using System.Text.Json;

namespace Mem;

/// <summary>
/// Light Tailscale integration: detect the installed app, show its status
/// and address, offer one-click install from the official source, and
/// start/stop it through the official CLI. Tailscale itself stays a
/// separate program that updates itself; nothing is embedded and no
/// secrets are read or stored.
/// </summary>
internal static class TailscaleHelper
{
    public sealed record Status(
        bool Installed, string? ExePath, string? BackendState,
        string? Address, string? HostName, string? Error);

    public static string? FindExe()
    {
        string[] candidates =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Tailscale", "tailscale.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Tailscale", "tailscale.exe")
        };
        foreach (string candidate in candidates)
            if (File.Exists(candidate)) return candidate;

        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (pathVar is not null)
        {
            foreach (string dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), "tailscale.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }
        return null;
    }

    public static async Task<Status> GetStatusAsync()
    {
        string? exe = FindExe();
        string? address = ControlBridge.FindTailscaleAddress()?.ToString();
        if (exe is null)
            return new Status(false, null, null, address, null, null);

        try
        {
            var (exit, stdout, _) = await RunCliAsync(exe, "status --json", 10_000);
            if (exit != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return new Status(true, exe, null, address, null,
                    "Tailscale is installed but its status could not be read. " +
                    "It may be stopped or signed out.");
            }
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            string? backend = root.TryGetProperty("BackendState", out var b)
                ? b.GetString() : null;
            string? hostName = null;
            if (root.TryGetProperty("Self", out var self))
            {
                if (self.TryGetProperty("HostName", out var h))
                    hostName = h.GetString();
                if (address is null &&
                    self.TryGetProperty("TailscaleIPs", out var ips) &&
                    ips.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ip in ips.EnumerateArray())
                    {
                        string? value = ip.GetString();
                        if (value is not null && value.Contains('.'))
                        {
                            address = value;
                            break;
                        }
                    }
                }
            }
            return new Status(true, exe, backend, address, hostName, null);
        }
        catch (Exception ex)
        {
            return new Status(true, exe, null, address, null,
                $"Could not query Tailscale: {ex.Message}");
        }
    }

    /// <summary>Runs `tailscale up` or `tailscale down`. Returns an error or null.</summary>
    public static async Task<string?> SetRunningAsync(bool up)
    {
        string? exe = FindExe();
        if (exe is null) return "Tailscale is not installed.";
        try
        {
            var (exit, _, stderr) = await RunCliAsync(exe, up ? "up" : "down", 60_000);
            if (exit != 0)
            {
                string detail = stderr.Trim();
                return $"tailscale {(up ? "up" : "down")} failed" +
                       (detail.Length > 0 ? $": {detail}" : ".") +
                       (up ? " You may need to sign in from the Tailscale app first." : "");
            }
            return null;
        }
        catch (Exception ex)
        {
            return $"Could not run Tailscale: {ex.Message}";
        }
    }

    /// <summary>
    /// One-click install from the official source: winget when available
    /// (visible console so the user sees progress and any prompts),
    /// otherwise the official download page in the browser.
    /// </summary>
    public static void StartInstall()
    {
        string winget = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", "winget.exe");
        try
        {
            if (File.Exists(winget))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = winget,
                    Arguments = "install --id Tailscale.Tailscale -e " +
                                "--accept-package-agreements --accept-source-agreements",
                    UseShellExecute = true
                });
                return;
            }
        }
        catch
        {
            // Fall through to the download page.
        }
        try
        {
            Process.Start(new ProcessStartInfo("https://tailscale.com/download/windows")
            {
                UseShellExecute = true
            })?.Dispose();
        }
        catch
        {
            // No browser handler; the Control panel still shows the state.
        }
    }

    private static async Task<(int Exit, string Stdout, string Stderr)> RunCliAsync(
        string exe, string arguments, int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Process did not start.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("Tailscale command timed out.");
        }
        // A grandchild inheriting the pipes must not hang us after exit.
        string stdout, stderr;
        try
        {
            stdout = await stdoutTask.WaitAsync(TimeSpan.FromSeconds(5));
            stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            stdout = ""; stderr = "";
        }
        return (process.ExitCode, stdout, stderr);
    }
}
