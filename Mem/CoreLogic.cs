namespace Mem;

/// <summary>
/// Pure, UI-free logic shared by the bridge, settings, and dialogs.
/// Kept free of WinForms so Mem.Tests can exercise it on any OS:
/// confirmation-exemption separation, Windows path validation,
/// session timing, HTTP request-head parsing, pairing/audit rate
/// limits, and the Allow-button contrast colours.
/// </summary>

internal enum ConfirmKind
{
    /// <summary>PowerShell / program execution. Its exemption means
    /// broad control for the rest of the session and is granted ONLY
    /// by approving an execution request.</summary>
    Execution,
    /// <summary>Open / launch / write-new-file. Approving one of these
    /// never grants the execution exemption.</summary>
    SessionAction,
    /// <summary>Delete / trash / move / overwrite / close / kill:
    /// always asked, never exempt.</summary>
    Always
}

/// <summary>
/// Session confirmation exemptions, deliberately split: the execution
/// exemption and the session-action exemption are independent flags.
/// Approving an open/launch/write can never unlock PowerShell, and
/// approving execution does not silently cover session actions either.
/// </summary>
internal sealed class SessionExemptions
{
    public bool ExecutionApproved { get; private set; }
    public bool SessionActionApproved { get; private set; }

    public bool IsExempt(ConfirmKind kind, bool reduceConfirmations)
    {
        if (!reduceConfirmations) return false;
        return kind switch
        {
            ConfirmKind.Execution => ExecutionApproved,
            ConfirmKind.SessionAction => SessionActionApproved,
            _ => false
        };
    }

    public void Grant(ConfirmKind kind, bool reduceConfirmations)
    {
        if (!reduceConfirmations) return;
        switch (kind)
        {
            case ConfirmKind.Execution:
                ExecutionApproved = true;
                break;
            case ConfirmKind.SessionAction:
                SessionActionApproved = true;
                break;
            case ConfirmKind.Always:
                break; // never exempt, never grants anything
        }
    }

    public void Reset()
    {
        ExecutionApproved = false;
        SessionActionApproved = false;
    }
}

internal static class SessionTiming
{
    public static bool IsExpired(DateTimeOffset now, DateTimeOffset expiresAt) =>
        now >= expiresAt;

    public static TimeSpan Remaining(DateTimeOffset now, DateTimeOffset expiresAt)
    {
        var left = expiresAt - now;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>Extend by 15 minutes, capped at 60 minutes remaining.
    /// Null when already expired or already at the cap.</summary>
    public static DateTimeOffset? Extend(DateTimeOffset now, DateTimeOffset expiresAt)
    {
        if (now >= expiresAt) return null;
        var cap = now.AddMinutes(60);
        var extended = expiresAt.AddMinutes(15);
        if (extended > cap) extended = cap;
        return extended <= expiresAt ? null : extended;
    }
}

/// <summary>
/// Windows path validation with Windows semantics on every OS (so the
/// tests mean the same thing on Linux): absolute drive paths only,
/// UNC/device paths rejected with ANY separator direction or mixture
/// (//host/share, \\host\share, /\host\share all normalize to UNC in
/// Windows), alternate data streams rejected, "." and ".." resolved
/// lexically after validation.
/// </summary>
internal static class PathValidation
{
    private static bool IsSeparator(char c) => c is '\\' or '/';

    public static bool IsFullyQualifiedWindowsPath(string? raw) =>
        raw is { Length: >= 3 } &&
        char.IsAsciiLetter(raw[0]) && raw[1] == ':' && IsSeparator(raw[2]);

    /// <summary>Returns the normalized path, or null with an error message.</summary>
    public static string? TryValidate(string? raw, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Missing \"path\".";
            return null;
        }
        // Two leading separators in any direction/mixture is UNC or a
        // device path once Windows normalizes it — reject before any
        // normalization can turn it into a network path (SMB auth leak).
        if (raw.Length >= 2 && IsSeparator(raw[0]) && IsSeparator(raw[1]))
        {
            string rest = raw[2..];
            error = rest.StartsWith(".", StringComparison.Ordinal) ||
                    rest.StartsWith("?", StringComparison.Ordinal)
                ? "Device paths are not allowed."
                : "Network (UNC) paths are not allowed.";
            return null;
        }
        if (!IsFullyQualifiedWindowsPath(raw))
        {
            error = "Path must be absolute (fully qualified).";
            return null;
        }
        // Reject alternate data streams ("C:\file.txt:stream"): any
        // colon after the drive colon.
        if (raw.AsSpan(2).Contains(':'))
        {
            error = "Alternate data streams are not allowed.";
            return null;
        }
        // Lexical normalization: unify separators, drop "." and empty
        // segments, resolve ".." without ever escaping the drive root.
        string drive = char.ToUpperInvariant(raw[0]) + ":";
        var segments = new List<string>();
        foreach (string segment in raw[2..].Split(
                     new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
        }
        return segments.Count == 0
            ? drive + "\\"
            : drive + "\\" + string.Join("\\", segments);
    }

    public static bool IsDriveRoot(string path) =>
        path.Length == 3 && path[1] == ':' && IsSeparator(path[2]);

    private static readonly string[] ExecutableExtensions =
    {
        ".exe", ".bat", ".cmd", ".ps1", ".lnk", ".msi", ".com",
        ".scr", ".vbs", ".js", ".jar"
    };

    /// <summary>Extensions /files/open must refuse: opening them with
    /// the shell handler would execute code, bypassing /exec rules.</summary>
    public static bool HasExecutableExtension(string path)
    {
        int dot = path.LastIndexOf('.');
        int sep = Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'));
        if (dot < 0 || dot < sep) return false;
        string ext = path[dot..].ToLowerInvariant();
        return ExecutableExtensions.Contains(ext);
    }
}

/// <summary>Parsed HTTP request head (request line + headers).</summary>
internal sealed record RequestHead(
    string Method,
    string Path,
    Dictionary<string, string> Headers,
    int ContentLength,
    bool Chunked,
    bool ExpectContinue);

internal static class HttpRequestParser
{
    /// <summary>
    /// Parses the header block (without the blank-line terminator).
    /// Returns null for a malformed request line or Content-Length.
    /// Body-size policy stays with the caller.
    /// </summary>
    public static RequestHead? ParseHead(string headerText)
    {
        string[] lines = headerText.Split("\r\n",
            StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        string[] first = lines[0].Split(' ');
        if (first.Length != 3 ||
            !first[2].StartsWith("HTTP/", StringComparison.Ordinal))
            return null;
        string method = first[0].ToUpperInvariant();
        string path = first[1].Split('?')[0];

        var headers = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        bool chunked = headers.TryGetValue("Transfer-Encoding", out var te) &&
            te.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        bool expectContinue = headers.TryGetValue("Expect", out var expect) &&
            expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase);

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out var cl) &&
            (!int.TryParse(cl, out contentLength) || contentLength < 0))
            return null;

        return new RequestHead(method, path, headers, contentLength,
            chunked, expectContinue);
    }
}

/// <summary>
/// Rate limit for pairing dialogs so a device on the tailnet cannot
/// flood the owner with approval prompts: at most
/// <see cref="MaxPrompts"/> dialogs per window, and a cooldown after
/// each denial/timeout. Pure: the caller supplies the clock.
/// </summary>
internal sealed class PairingRateLimiter
{
    public const int MaxPrompts = 5;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DenialCooldown = TimeSpan.FromSeconds(30);

    private readonly List<DateTimeOffset> _prompts = new();
    private DateTimeOffset _cooldownUntil = DateTimeOffset.MinValue;

    /// <summary>Seconds to wait before another dialog, or 0 if allowed now.
    /// Does not record the attempt; call <see cref="RecordPrompt"/> when
    /// a dialog is actually shown.</summary>
    public int RetryAfterSeconds(DateTimeOffset now)
    {
        _prompts.RemoveAll(t => now - t >= Window);
        int wait = 0;
        if (now < _cooldownUntil)
            wait = Math.Max(wait,
                (int)Math.Ceiling((_cooldownUntil - now).TotalSeconds));
        if (_prompts.Count >= MaxPrompts)
        {
            var oldest = _prompts.Min();
            wait = Math.Max(wait,
                (int)Math.Ceiling((oldest + Window - now).TotalSeconds));
        }
        return wait;
    }

    public void RecordPrompt(DateTimeOffset now) => _prompts.Add(now);

    public void RecordDenial(DateTimeOffset now) =>
        _cooldownUntil = now + DenialCooldown;

    public void Reset()
    {
        _prompts.Clear();
        _cooldownUntil = DateTimeOffset.MinValue;
    }
}

/// <summary>
/// Aggregates repetitive failure audit entries (auth rejections,
/// pairing rejections, request errors) so a flood cannot rotate the
/// audit log and erase evidence: the first occurrence in each window
/// is written, repeats are counted, and the next written entry for
/// the same key carries the suppressed count. Nothing is silently
/// dropped — the count is preserved in the log.
/// </summary>
internal sealed class AuditFailureAggregator
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private readonly Dictionary<string, (DateTimeOffset LastWritten, int Suppressed)>
        _state = new();

    /// <summary>True when this occurrence should be written now;
    /// <paramref name="suppressed"/> is how many repeats were folded
    /// into it since the previous written entry for the key.</summary>
    public bool ShouldWrite(string key, DateTimeOffset now, out int suppressed)
    {
        suppressed = 0;
        if (_state.TryGetValue(key, out var entry) &&
            now - entry.LastWritten < Window)
        {
            _state[key] = (entry.LastWritten, entry.Suppressed + 1);
            return false;
        }
        if (_state.TryGetValue(key, out var previous))
            suppressed = previous.Suppressed;
        _state[key] = (now, 0);
        return true;
    }
}

/// <summary>
/// Allow-button greens, darkened so white text meets WCAG AA
/// (≥ 4.5:1) at the top and bottom of the gradient, normally and on
/// hover (the button lightens by +14 per channel on hover).
/// </summary>
internal static class AllowButtonColors
{
    public static readonly (int R, int G, int B) Top = (25, 110, 45);
    public static readonly (int R, int G, int B) Bottom = (15, 81, 50);
    public const int HoverShift = 14;

    public static double ContrastWithWhite((int R, int G, int B) color)
    {
        static double Channel(int value)
        {
            double c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        double luminance = 0.2126 * Channel(color.R) +
                           0.7152 * Channel(color.G) +
                           0.0722 * Channel(color.B);
        return 1.05 / (luminance + 0.05);
    }
}
