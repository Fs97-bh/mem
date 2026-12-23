using System.Text;
using System.Text.Json;

namespace Mem;

/// <summary>
/// Append-only local audit log at %LocalAppData%\Mem\audit-log.jsonl.
/// Entries never contain secrets or file/script contents.
/// </summary>
internal sealed class AuditLog
{
    private const long MaxBytes = 10 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly string _path;
    private bool _healthy = true;
    private string? _lastError;

    /// <summary>Raised when a write fails (and again when it recovers),
    /// so the UI can show the failure instead of swallowing it.</summary>
    public event Action? HealthChanged;

    public bool Healthy { get { lock (_gate) return _healthy; } }
    public string? LastError { get { lock (_gate) return _lastError; } }

    public AuditLog()
    {
        Directory.CreateDirectory(AppSettings.DataDir);
        _path = Path.Combine(AppSettings.DataDir, "audit-log.jsonl");
    }

    public string FilePath => _path;

    /// <summary>Writes one entry. Returns false when the write failed;
    /// callers performing dangerous actions must treat that as a stop,
    /// never proceed unaudited.</summary>
    public bool Write(string eventName, params (string Key, object? Value)[] fields)
    {
        try
        {
            var entry = new Dictionary<string, object?>
            {
                ["ts"] = DateTimeOffset.Now.ToString("o"),
                ["event"] = eventName
            };
            foreach (var (key, value) in fields)
                entry[key] = value;

            string line = JsonSerializer.Serialize(entry);
            lock (_gate)
            {
                RotateIfNeeded();
                File.AppendAllText(_path, line + "\n", Encoding.UTF8);
            }
            SetHealth(true, null);
            return true;
        }
        catch (Exception ex)
        {
            // Visible failure, never silent: the UI warns and dangerous
            // actions refuse to run unaudited.
            SetHealth(false, ex.GetType().Name);
            return false;
        }
    }

    private void SetHealth(bool healthy, string? error)
    {
        bool changed;
        lock (_gate)
        {
            changed = _healthy != healthy;
            _healthy = healthy;
            _lastError = error;
        }
        if (changed) HealthChanged?.Invoke();
    }

    /// <summary>Returns the most recent entries as parsed JSON objects, oldest first.</summary>
    public List<JsonElement> ReadRecent(int count)
    {
        var result = new List<JsonElement>();
        try
        {
            string[] lines;
            lock (_gate)
            {
                if (!File.Exists(_path)) return result;
                // Read only the tail: the log can reach 10 MB and the
                // Log panel refreshes every couple of seconds.
                using var fs = new FileStream(_path, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite);
                const int tailBytes = 1024 * 1024;
                if (fs.Length > tailBytes) fs.Seek(-tailBytes, SeekOrigin.End);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                string text = reader.ReadToEnd();
                lines = text.Split('\n');
                if (fs.Length > tailBytes && lines.Length > 0)
                    lines = lines[1..]; // drop the partial first line
            }
            foreach (string line in lines.TakeLast(count))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    result.Add(doc.RootElement.Clone());
                }
                catch
                {
                    // Skip a corrupt line rather than failing the whole read.
                }
            }
        }
        catch
        {
            // Return whatever was collected.
        }
        return result;
    }

    /// <summary>Human-readable recent lines for the Log panel, newest last.</summary>
    public List<string> ReadRecentText(int count)
    {
        var lines = new List<string>();
        foreach (var entry in ReadRecent(count))
        {
            string ts = entry.TryGetProperty("ts", out var t) ? t.GetString() ?? "" : "";
            string ev = entry.TryGetProperty("event", out var e) ? e.GetString() ?? "" : "";
            var extras = new List<string>();
            foreach (var prop in entry.EnumerateObject())
            {
                if (prop.Name is "ts" or "event") continue;
                extras.Add($"{prop.Name}={prop.Value}");
            }
            string time = ts.Length >= 19 ? ts[..19].Replace('T', ' ') : ts;
            lines.Add(extras.Count > 0 ? $"{time}  {ev}  {string.Join(" ", extras)}" : $"{time}  {ev}");
        }
        return lines;
    }

    /// <summary>Writes the rotated (old) log then the current log to
    /// <paramref name="path"/>, oldest first. No secrets are logged.</summary>
    public bool ExportTo(string path)
    {
        try
        {
            lock (_gate)
            {
                using var output = new FileStream(path, FileMode.Create,
                    FileAccess.Write, FileShare.None);
                string old = Path.Combine(AppSettings.DataDir,
                    "audit-log.old.jsonl");
                foreach (string source in new[] { old, _path })
                {
                    if (!File.Exists(source)) continue;
                    using var input = new FileStream(source, FileMode.Open,
                        FileAccess.Read, FileShare.ReadWrite);
                    input.CopyTo(output);
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void RotateIfNeeded()
    {
        try
        {
            var info = new FileInfo(_path);
            if (info.Exists && info.Length > MaxBytes)
            {
                string old = Path.Combine(AppSettings.DataDir, "audit-log.old.jsonl");
                File.Move(_path, old, overwrite: true);
            }
        }
        catch
        {
            // Rotation failure must not block appending.
        }
    }
}
