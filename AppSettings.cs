using System.Text.Json;

namespace Mem;

/// <summary>Simple JSON settings stored under %LocalAppData%\Mem. No secrets.</summary>
internal sealed class AppSettings
{
    /// <summary>Default page zoom: a little larger than 100% so the chat
    /// does not feel small. Adjustable with Ctrl + / - and saved.</summary>
    public const double DefaultZoom = 1.1;

    public int X { get; set; } = -1;
    public int Y { get; set; } = -1;
    public int Width { get; set; } = 1280;
    public int Height { get; set; } = 800;
    public bool Maximized { get; set; }
    public bool BarsHidden { get; set; }
    public double Zoom { get; set; } = DefaultZoom;
    /// <summary>True once the user changes zoom themselves; until then the
    /// clearer default applies even to settings saved by older phases.</summary>
    public bool ZoomCustomized { get; set; }
    /// <summary>Interface font size in points (Mem's own UI, not the chat
    /// page — that is <see cref="Zoom"/>). Applied immediately and saved.</summary>
    public double InterfaceFontSize { get; set; } = 10.0;
    public const double MinInterfaceFontSize = 8.5;
    public const double MaxInterfaceFontSize = 14.0;
    /// <summary>Ask once per control session before executing commands.</summary>
    public bool ReduceConfirmations { get; set; } = true;
    /// <summary>Keep the window above other windows.</summary>
    public bool AlwaysOnTop { get; set; }
    /// <summary>Start with Windows (minimized to tray, control off). Off by default.</summary>
    public bool StartWithWindows { get; set; }
    /// <summary>Last muse.ai page, restored on start. Only ever a
    /// muse.ai URL (validated on load and on save).</summary>
    public string? LastUrl { get; set; }
    /// <summary>Custom download folder; null = the user's Downloads.</summary>
    public string? DownloadFolder { get; set; }

    public string EffectiveDownloadFolder =>
        !string.IsNullOrWhiteSpace(DownloadFolder)
            ? DownloadFolder
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads");

    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mem");

    private static string FilePath => Path.Combine(DataDir, "settings.json");
    private static string BackupPath => Path.Combine(DataDir, "settings.bak.json");

    public static AppSettings Load()
    {
        // Primary file first; if it is missing or corrupt, fall back to
        // the automatic backup instead of silently losing every setting.
        return TryLoad(FilePath) ?? TryLoad(BackupPath) ?? new AppSettings();
    }

    private static AppSettings? TryLoad(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var loaded = JsonSerializer.Deserialize<AppSettings>(
                File.ReadAllText(path));
            if (loaded is null) return null;
            loaded.Normalize();
            return loaded;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Clamp/validate every field; also used after Import.</summary>
    public void Normalize()
    {
        if (!double.IsFinite(Zoom)) Zoom = DefaultZoom;
        Zoom = Math.Clamp(Zoom, 0.25, 5.0);
        if (!ZoomCustomized && Math.Abs(Zoom - 1.0) < 0.001)
            Zoom = DefaultZoom;
        if (!double.IsFinite(InterfaceFontSize)) InterfaceFontSize = 10.0;
        InterfaceFontSize = Math.Clamp(InterfaceFontSize,
            MinInterfaceFontSize, MaxInterfaceFontSize);
        Width = Math.Clamp(Width, 560, 10000);
        Height = Math.Clamp(Height, 420, 10000);
        if (!IsMuseUrl(LastUrl)) LastUrl = null;
        if (!PathValidation.IsFullyQualifiedWindowsPath(DownloadFolder))
            DownloadFolder = null;
    }

    public static bool IsMuseUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" &&
        (uri.Host.Equals("muse.ai", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".muse.ai", StringComparison.OrdinalIgnoreCase));

    /// <summary>Human-readable list of what importing
    /// <paramref name="imported"/> would change, shown before the
    /// import is applied so nothing (start-with-Windows, reduced
    /// confirmations, download folder) changes silently.</summary>
    public List<string> DescribeChanges(AppSettings imported)
    {
        var changes = new List<string>();
        void Check<T>(string name, T current, T next)
        {
            if (!EqualityComparer<T>.Default.Equals(current, next))
                changes.Add($"{name}: {current} -> {next}");
        }
        Check("Reduce confirmations", ReduceConfirmations, imported.ReduceConfirmations);
        Check("Start with Windows", StartWithWindows, imported.StartWithWindows);
        Check("Always on top", AlwaysOnTop, imported.AlwaysOnTop);
        Check("Hide sidebar", BarsHidden, imported.BarsHidden);
        Check("Interface font size", InterfaceFontSize, imported.InterfaceFontSize);
        Check("Chat zoom", Zoom, imported.Zoom);
        Check("Download folder", DownloadFolder ?? "(Downloads)",
            imported.DownloadFolder ?? "(Downloads)");
        Check("Window size", $"{Width}x{Height}",
            $"{imported.Width}x{imported.Height}");
        Check("Last page", LastUrl ?? "(home)", imported.LastUrl ?? "(home)");
        return changes;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            // Atomic replace so a crash mid-save cannot corrupt settings.
            string json = JsonSerializer.Serialize(this,
                new JsonSerializerOptions { WriteIndented = true });
            string temp = FilePath + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, FilePath, overwrite: true);
            // Keep a same-content backup so a corrupt primary file can
            // be recovered on the next start. Settings hold no secrets.
            string backupTemp = BackupPath + ".tmp";
            File.WriteAllText(backupTemp, json);
            File.Move(backupTemp, BackupPath, overwrite: true);
        }
        catch
        {
            // Settings are best-effort; never crash the app over them.
        }
    }
}
