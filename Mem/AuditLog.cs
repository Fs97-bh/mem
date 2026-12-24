using System.Security.Cryptography;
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
    // Item 43 — hash chain state: sequence number and hash of the
    // last entry written, seeded from the existing log at startup so
    // the chain survives restarts and rotation.
    private long _seq;
    private string _prevHash = "";

    /// <summary>Raised when a write fails (and again when it recovers),
    /// so the UI can show the failure instead of swallowing it.</summary>
    public event Action? HealthChanged;

    public bool Healthy { get { lock (_gate) return _healthy; } }
    public string? LastError { get { lock (_gate) return _lastError; } }

    public AuditLog()
    {
        Directory.CreateDirectory(AppSettings.DataDir);
        _path = Path.Combine(AppSettings.DataDir, "audit-log.jsonl");
        SeedChain();
    }

    private static string OldPath => Path.Combine(AppSettings.DataDir,
        "audit-log.old.jsonl");

    /// <summary>Reads the last line of the current (or rotated) log to
    /// continue the hash chain. A legacy pre-chain line seeds the chain
    /// with its own hash, so tampering with legacy entries is also
    /// detectable from the first chained entry onward.</summary>
    private void SeedChain()
    {
        try
        {
            string? last = LastLine(_path) ?? LastLine(OldPath);
            if (last is null) return;
            using var doc = JsonDocument.Parse(last);
            var root = doc.RootElement;
            if (root.TryGetProperty("hash", out var hash) &&
                hash.GetString() is { } h)
            {
                _prevHash = h;
                if (root.TryGetProperty("seq", out var seq) &&
                    seq.TryGetInt64(out long n))
                    _seq = n;
            }
            else
            {
                _prevHash = HashOf(last);
            }
        }
        catch
        {
            // Unreadable tail: chain restarts; VerifyChain reports the
            // discontinuity instead of hiding it.
            _prevHash = "";
        }
    }

    private static string? LastLine(string path)
    {
        if (!File.Exists(path)) return null;
        using var fs = new FileStream(path, FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite);
        const int tailBytes = 256 * 1024;
        if (fs.Length > tailBytes) fs.Seek(-tailBytes, SeekOrigin.End);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        string[] lines = reader.ReadToEnd().Split('\n');
        for (int i = lines.Length - 1; i >= 0; i--)
            if (!string.IsNullOrWhiteSpace(lines[i]))
                return lines[i].TrimEnd('\r');
        return null;
    }

    private static string HashOf(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
            .ToLowerInvariant();

    /// <summary>Item 44 — events whose loss in a power cut would erase
    /// evidence of a dangerous action get a flush to disk; routine
    /// entries rely on the OS buffer so the log stays cheap.</summary>
    private static bool IsCritical(string eventName) =>
        eventName.StartsWith("session_", StringComparison.Ordinal) ||
        eventName.StartsWith("pair_", StringComparison.Ordinal) ||
        eventName.StartsWith("exec_", StringComparison.Ordinal) ||
        eventName.Contains("delete", StringComparison.Ordinal) ||
        eventName.Contains("kill", StringComparison.Ordinal) ||
        eventName.Contains("move", StringComparison.Ordinal) ||
        eventName.Contains("write", StringComparison.Ordinal) ||
        eventName.EndsWith("_denied", StringComparison.Ordinal);


    public string FilePath => _path;

    /// <summary>Writes one entry. Returns false when the write failed;
    /// callers performing dangerous actions must treat that as a stop,
    /// never proceed unaudited.</summary>
    public bool Write(string eventName, params (string Key, object? Value)[] fields)
    {
        try
        {
            lock (_gate)
            {
                var entry = new Dictionary<string, object?>
                {
                    ["ts"] = DateTimeOffset.Now.ToString("o"),
                    ["event"] = eventName,
                    ["seq"] = _seq + 1,
                    ["prev"] = _prevHash
                };
                foreach (var (key, value) in fields)
                    entry[key] = value;

                // Hash over the canonical entry without the hash field
                // itself; VerifyChain recomputes exactly this.
                string canonical = JsonSerializer.Serialize(entry,
                    MemJsonCompactContext.Default.DictionaryStringObject);
                string hash = HashOf(_prevHash + "\n" + canonical);
                entry["hash"] = hash;
                string line = JsonSerializer.Serialize(entry,
                    MemJsonCompactContext.Default.DictionaryStringObject);

                RotateIfNeeded();
                using (var stream = new FileStream(_path, FileMode.Append,
                           FileAccess.Write, FileShare.Read))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
                    stream.Write(bytes, 0, bytes.Length);
                    // Selective flush (item 44): critical events reach
                    // the disk before the action they describe runs.
                    stream.Flush(flushToDisk: IsCritical(eventName));
                }
                _seq++;
                _prevHash = hash;
            }
            LocalCounters.AuditWrite();
            SetHealth(true, null);
            return true;
        }
        catch (Exception ex)
        {
            // Visible failure, never silent: the UI warns and dangerous
            // actions refuse to run unaudited.
            LocalCounters.AuditWriteFailure();
            SetHealth(false, ex.GetType().Name);
            return false;
        }
    }

    /// <summary>Item 43 — recomputes the hash chain over the rotated
    /// and current logs. Legacy pre-chain entries are counted as the
    /// seed, not as failures. Returns (ok, chainedEntries, firstBad).</summary>
    public (bool Ok, int Chained, string? FirstBad) VerifyChain()
    {
        int chained = 0;
        string prev = "";
        bool seeded = false;
        try
        {
            lock (_gate)
            {
                foreach (string path in new[] { OldPath, _path })
                {
                    if (!File.Exists(path)) continue;
                    foreach (string raw in File.ReadLines(path))
                    {
                        if (string.IsNullOrWhiteSpace(raw)) continue;
                        string line = raw.TrimEnd('\r');
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("hash", out var hashEl) ||
                            hashEl.GetString() is not { } stored)
                        {
                            // Legacy entry: it becomes the seed the
                            // first chained entry must point back to.
                            prev = HashOf(line);
                            seeded = true;
                            continue;
                        }
                        string entryPrev =
                            root.TryGetProperty("prev", out var prevEl)
                                ? prevEl.GetString() ?? "" : "";
                        if (seeded && entryPrev != prev)
                            return (false, chained,
                                $"seq chain break at entry {chained + 1}");
                        // Rebuild the canonical form: same properties,
                        // same order, minus the hash field.
                        var entry = new Dictionary<string, object?>();
                        foreach (var prop in root.EnumerateObject())
                        {
                            if (prop.Name == "hash") continue;
                            entry[prop.Name] = prop.Value.ValueKind switch
                            {
                                JsonValueKind.String => prop.Value.GetString(),
                                JsonValueKind.True => true,
                                JsonValueKind.False => false,
                                JsonValueKind.Null => null,
                                JsonValueKind.Number when
                                    prop.Value.TryGetInt64(out long n) => n,
                                _ => prop.Value.GetRawText()
                            };
                        }
                        string canonical = JsonSerializer.Serialize(entry,
                            MemJsonCompactContext.Default.DictionaryStringObject);
                        if (HashOf(entryPrev + "\n" + canonical) != stored)
                            return (false, chained,
                                $"hash mismatch at entry {chained + 1}");
                        prev = stored;
                        seeded = true;
                        chained++;
                    }
                }
            }
            return (true, chained, null);
        }
        catch (Exception ex)
        {
            return (false, chained, ex.GetType().Name);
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
                if (prop.Name is "ts" or "event" or "seq" or "prev" or "hash") continue;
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
                string old = OldPath;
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
                string old = OldPath;
                File.Move(_path, old, overwrite: true);
            }
        }
        catch
        {
            // Rotation failure must not block appending.
        }
    }
}
