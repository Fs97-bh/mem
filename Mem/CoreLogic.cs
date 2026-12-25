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
    private static readonly char[] Separators = { '\\', '/' };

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
            error = rest.StartsWith('.') ||
                    rest.StartsWith('?')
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
        // Every real segment is also checked against Windows name
        // rules the lexical form could hide behind: trailing dots or
        // spaces (Windows strips them, so "evil.exe." IS "evil.exe"),
        // reserved device names (CON, NUL, COM1... with any
        // extension), and characters Windows forbids in names.
        string drive = char.ToUpperInvariant(raw[0]) + ":";
        var segments = new List<string>();
        foreach (string segment in raw[2..].Split(
                     Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                continue;
            }
            if (segment.EndsWith('.') || segment.EndsWith(' '))
            {
                error = "Path segments must not end with a dot or space.";
                return null;
            }
            if (segment.Any(c => c < ' ' || c is '<' or '>' or '"' or '|' or '?' or '*'))
            {
                error = "Path contains characters Windows forbids in names.";
                return null;
            }
            string stem = segment.Split('.')[0].ToUpperInvariant();
            if (ReservedNames.Contains(stem))
            {
                error = "Reserved Windows device names are not allowed.";
                return null;
            }
            segments.Add(segment);
        }
        return segments.Count == 0
            ? drive + "\\"
            : drive + "\\" + string.Join("\\", segments);
    }

    public static bool IsDriveRoot(string path) =>
        path.Length == 3 && path[1] == ':' && IsSeparator(path[2]);

    private static readonly HashSet<string> ReservedNames = new()
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3"
    };

    private static readonly string[] ExecutableExtensions =
    {
        ".exe", ".bat", ".cmd", ".ps1", ".psm1", ".lnk", ".msi", ".msp",
        ".com", ".scr", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".ws", ".hta", ".cpl", ".msc", ".reg", ".inf", ".url", ".scf",
        ".jar", ".msix", ".appx", ".application", ".gadget", ".xbap",
        ".xap", ".msh", ".pif", ".csh"
    };

    /// <summary>The extension Windows would actually use: trailing
    /// dots/spaces are stripped by Windows, so "evil.exe." and
    /// "evil.exe " both mean ".exe". Lowercase, with the dot, or "".</summary>
    public static string EffectiveExtension(string path)
    {
        string trimmed = path.TrimEnd('.', ' ');
        int dot = trimmed.LastIndexOf('.');
        int sep = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        return dot < 0 || dot < sep ? "" : trimmed[dot..].ToLowerInvariant();
    }

    /// <summary>Extensions /files/open must refuse: opening them with
    /// the shell handler would execute code, bypassing /exec rules.</summary>
    public static bool HasExecutableExtension(string path) =>
        ExecutableExtensions.Contains(EffectiveExtension(path));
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
            // Strict head parsing: a malformed line, an obs-fold
            // continuation, whitespace inside a header name, or ANY
            // duplicated header (Authorization, Content-Length, Host,
            // Origin...) rejects the whole request. "Last one wins"
            // is how smuggled second values slip past a check that
            // read the first.
            if (line.Length == 0 || line[0] is ' ' or '\t') return null;
            int colon = line.IndexOf(':');
            if (colon <= 0) return null;
            string name = line[..colon];
            if (name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
                return null;
            if (!headers.TryAdd(name, line[(colon + 1)..].Trim()))
                return null;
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
/// Risk classification for launch / write / open, so the confirmation
/// kind matches what the action can actually do. The gap this closes:
/// launching an interpreter (PowerShell, cmd, Python...) or any
/// program with arguments was classified as a plain session action,
/// so one innocent launch approval silently covered command
/// execution for the rest of the session.
/// </summary>
internal static class RiskClassifier
{
    private static readonly HashSet<string> Interpreters = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "powershell", "pwsh", "cmd", "conhost", "wt", "bash", "wsl",
        "python", "pythonw", "py", "node", "deno", "bun", "ruby",
        "perl", "php", "lua", "wscript", "cscript", "mshta",
        "rundll32", "regsvr32", "installutil", "msbuild", "forfiles",
        "pcalua", "java", "javaw", "dotnet", "reg", "regedit", "sc",
        "schtasks", "at", "net", "netsh", "curl", "certutil",
        "bitsadmin", "msiexec", "wmic", "vssadmin", "bcdedit"
    };

    /// <summary>The bare program name Windows would resolve, with
    /// trailing dots/spaces (which Windows strips) removed and any
    /// extension dropped: "C:\x\PowerShell.exe." -> "powershell".</summary>
    public static string ProgramStem(string program)
    {
        string name = program.Trim().TrimEnd('.', ' ');
        int sep = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
        if (sep >= 0) name = name[(sep + 1)..];
        int dot = name.LastIndexOf('.');
        if (dot > 0) name = name[..dot];
        return name.ToLowerInvariant();
    }

    public static bool IsInterpreter(string program) =>
        Interpreters.Contains(ProgramStem(program));

    /// <summary>Launching an interpreter, or ANY program with
    /// arguments, is execution: arguments are where the code hides.
    /// Only a plain program with no arguments stays a session action.</summary>
    public static ConfirmKind ClassifyLaunch(string program, bool hasArguments) =>
        hasArguments || IsInterpreter(program)
            ? ConfirmKind.Execution
            : ConfirmKind.SessionAction;

    /// <summary>Writing a new file is a session action only when it
    /// cannot become persistence or later execution: executable /
    /// script / shortcut extensions and sensitive destinations
    /// (Startup, Mem's own data, WebView2 profile, Windows system
    /// folders) always ask, every time. Overwrite always asks too
    /// (handled by the caller passing exists: true).</summary>
    public static ConfirmKind ClassifyWrite(string path, bool exists)
    {
        if (exists) return ConfirmKind.Always;
        if (PathValidation.HasExecutableExtension(path))
            return ConfirmKind.Always;
        string p = path.Replace('/', '\\');
        string[] sensitive =
        {
            "\\Start Menu\\Programs\\Startup\\",
            "\\AppData\\Local\\Mem\\",
            "\\EBWebView\\",
            "\\Windows\\System32\\", "\\Windows\\SysWOW64\\",
            "\\Windows\\Tasks\\", "\\ProgramData\\Microsoft\\Windows\\Start Menu\\"
        };
        foreach (string marker in sensitive)
            if (p.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return ConfirmKind.Always;
        if (p.EndsWith("\\Start Menu\\Programs\\Startup",
                StringComparison.OrdinalIgnoreCase))
            return ConfirmKind.Always;
        return ConfirmKind.SessionAction;
    }

    private static readonly string[] ActiveContentExtensions =
        { ".html", ".htm", ".xhtml", ".svg", ".xml", ".mht", ".mhtml" };

    /// <summary>Opening active web content runs script in the default
    /// browser, so it always asks; plain documents stay session
    /// actions. Executable extensions are refused outright upstream.</summary>
    public static ConfirmKind ClassifyOpen(string path) =>
        ActiveContentExtensions.Contains(
            PathValidation.EffectiveExtension(path))
            ? ConfirmKind.Always
            : ConfirmKind.SessionAction;
}

/// <summary>
/// Browser-origin defense for the bridge listener. A web page in the
/// owner's browser must never drive the bridge: browsers attach
/// Origin/Referer to cross-origin requests, our own clients never
/// do, and the Host header must name exactly the Tailscale address
/// and port the listener bound (DNS-rebinding defense).
/// </summary>
internal static class OriginHostGuard
{
    public static bool HasBrowserOrigin(
        IReadOnlyDictionary<string, string> headers) =>
        headers.ContainsKey("Origin") || headers.ContainsKey("Referer");

    public static bool IsHostAllowed(
        IReadOnlyDictionary<string, string> headers,
        string listenAddress, int port)
    {
        if (!headers.TryGetValue("Host", out string? host) ||
            string.IsNullOrWhiteSpace(host))
            return false;
        host = host.Trim();
        return host.Equals(listenAddress, StringComparison.OrdinalIgnoreCase) ||
               host.Equals($"{listenAddress}:{port}",
                   StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Sliding-window rate limit for privacy-sensitive reads (screenshot,
/// file read/list, processes, info, log): each action type gets its
/// own budget per minute, refused honestly with a retry delay.
/// Pure: the caller supplies the clock.
/// </summary>
internal sealed class SlidingWindowLimiter
{
    private readonly int _max;
    private readonly TimeSpan _window;
    private readonly Queue<DateTimeOffset> _hits = new();

    public SlidingWindowLimiter(int max, TimeSpan window)
    {
        _max = max;
        _window = window;
    }

    public bool TryAcquire(DateTimeOffset now, out int retryAfterSeconds)
    {
        while (_hits.Count > 0 && now - _hits.Peek() >= _window)
            _hits.Dequeue();
        if (_hits.Count >= _max)
        {
            retryAfterSeconds = Math.Max(1,
                (int)Math.Ceiling((_hits.Peek() + _window - now).TotalSeconds));
            return false;
        }
        _hits.Enqueue(now);
        retryAfterSeconds = 0;
        return true;
    }

    public void Reset() => _hits.Clear();
}

/// <summary>Idle invalidation: a paired session with no authorized
/// activity for this long stops itself, like lock and sleep do.</summary>
internal static class IdlePolicy
{
    public static readonly TimeSpan MaxIdle = TimeSpan.FromMinutes(30);

    public static bool IsIdleTooLong(
        DateTimeOffset lastActivity, DateTimeOffset now) =>
        now - lastActivity >= MaxIdle;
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

/// <summary>How Mem treats a URL the page asks to open or navigate to.</summary>
internal enum UrlKind
{
    /// <summary>https on the exact muse.ai host: stays inside Mem.</summary>
    Internal,
    /// <summary>about:blank / blob: / data: popup shells (sign-in flows
    /// open about:blank first): a real child window sharing the profile.</summary>
    ChildWindow,
    /// <summary>Other http/https: the default browser.</summary>
    ExternalWeb,
    /// <summary>mailto:/tel: — harmless hand-off, no confirmation.</summary>
    ExternalSchemeAllowed,
    /// <summary>Other app protocols (steam:, etc.): ask first.</summary>
    ExternalSchemeConfirm,
    /// <summary>javascript:/file:/vbscript: and anything unparsable.</summary>
    Blocked
}

internal static class UrlClassifier
{
    public static UrlKind Classify(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return UrlKind.Blocked;
        string trimmed = url.Trim();
        if (trimmed.Equals("about:blank", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("about:blank#", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("about:blank?", StringComparison.OrdinalIgnoreCase))
            return UrlKind.ChildWindow;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return UrlKind.Blocked;
        switch (uri.Scheme.ToLowerInvariant())
        {
            case "blob":
            case "data":
                return UrlKind.ChildWindow;
            case "https":
                // Exact host only (4.0.18): subdomains are external,
                // so a compromised *.muse.ai page gets no trust.
                // 4.0.24: userinfo / non-default port on the exact
                // host is not the real site shell (phishing shape,
                // e.g. https://muse.ai@evil or muse.ai:8443), so
                // it gets no internal trust, message or permission
                // rights; it opens externally like any other site.
                return uri.Host.Equals("muse.ai", StringComparison.OrdinalIgnoreCase)
                    && uri.IsDefaultPort
                    && string.IsNullOrEmpty(uri.UserInfo)
                    ? UrlKind.Internal
                    : UrlKind.ExternalWeb;
            case "http":
                return UrlKind.ExternalWeb;
            case "mailto":
            case "tel":
                return UrlKind.ExternalSchemeAllowed;
            case "javascript":
            case "vbscript":
            case "file":
            case "about":
                return UrlKind.Blocked;
            default:
                return UrlKind.ExternalSchemeConfirm;
        }
    }

    /// <summary>Web messages are honored only from a muse.ai page.</summary>
    public static bool IsTrustedMessageSource(string? source) =>
        Classify(source) == UrlKind.Internal;
}

internal enum PermissionDecision { Deny, Ask }

internal static class PermissionPolicy
{
    /// <summary>Explicit WebView2 permission policy: only a muse.ai page
    /// may even ask, and only for microphone/camera/notifications/
    /// clipboard-read. Everything else (geolocation, sensors, MIDI,
    /// file system, autoplay...) is denied without a prompt.</summary>
    public static PermissionDecision Decide(string? kind, string? source)
    {
        if (!UrlClassifier.IsTrustedMessageSource(source))
            return PermissionDecision.Deny;
        return kind switch
        {
            "Microphone" or "Camera" or "Notifications" or "ClipboardRead"
                => PermissionDecision.Ask,
            _ => PermissionDecision.Deny
        };
    }
}

internal enum ProcessRecovery { ReloadOnce, Wait, Recreate, Ignore }

internal static class ProcessFailurePolicy
{
    /// <summary>Recovery by WebView2 process-failure kind name:
    /// renderer death reloads once, unresponsive waits, browser death
    /// needs a rebuilt view, utility/gpu deaths are not page failures.</summary>
    public static ProcessRecovery Decide(string? kind, bool reloadAttempted) =>
        kind switch
        {
            "RenderProcessExited" or "FrameRenderProcessExited" =>
                reloadAttempted ? ProcessRecovery.Recreate : ProcessRecovery.ReloadOnce,
            "RenderProcessUnresponsive" => ProcessRecovery.Wait,
            "BrowserProcessExited" => ProcessRecovery.Recreate,
            _ => ProcessRecovery.Ignore
        };
}

/// <summary>Integer rectangle for pure window-placement logic.</summary>
internal readonly record struct RectI(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

internal static class WindowPlacement
{
    /// <summary>Clamps a window so a usable part stays on a connected
    /// screen's working area. Already-visible windows are untouched;
    /// fully off-screen windows move onto the first working area.</summary>
    public static (int X, int Y) EnsureOnScreen(
        int x, int y, int width, int height, IReadOnlyList<RectI> areas)
    {
        if (areas.Count == 0) return (x, y);
        foreach (var area in areas)
        {
            int visibleW = Math.Min(x + width, area.Right) - Math.Max(x, area.X);
            int visibleH = Math.Min(y + height, area.Bottom) - Math.Max(y, area.Y);
            if (visibleW >= 200 && visibleH >= 100)
            {
                // Keep it reachable: title bar area inside the screen.
                // 4.0.24: Math.Clamp throws when min > max, which a
                // tiny working area (or a very narrow window) could
                // produce; pin to the area edge instead of crashing.
                int cx = Math.Clamp(x, area.X - width + 200,
                    Math.Max(area.X - width + 200, area.Right - 200));
                int cy = Math.Clamp(y, area.Y,
                    Math.Max(area.Y, area.Bottom - 60));
                return (cx, cy);
            }
        }
        var first = areas[0];
        return (first.X + Math.Max(0, (first.Width - width) / 2),
                first.Y + Math.Max(0, (first.Height - height) / 2));
    }
}


/// <summary>Escapes control/bidi characters in dialog text so a
/// request cannot visually reorder or hide what fadhel approves.
/// Shown as \uXXXX; ordinary text (incl. Arabic) is untouched.</summary>
internal static class DialogText
{
    public static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // 4.0.24 fast path: most dialog text is clean; avoid the
        // StringBuilder + copy when nothing needs escaping.
        bool clean = true;
        foreach (char c in text)
        {
            if (NeedsEscape(c)) { clean = false; break; }
        }
        if (clean) return text;
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (NeedsEscape(c))
                sb.Append(System.Globalization.CultureInfo.InvariantCulture,
                    $"\\u{(int)c:X4}");
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool NeedsEscape(char c) =>
        c is '\u202A' or '\u202B' or '\u202C' or '\u202D'
            or '\u202E' or '\u2066' or '\u2067' or '\u2068'
            or '\u2069' or '\u200E' or '\u200F' or '\u061C'
            or '\uFEFF' or '\u007F'
        || (c < ' ' && c is not ('\n' or '\r' or '\t'));
}

/// <summary>Download policy: executable/script downloads always need
/// local confirmation; ordinary files download directly.</summary>
internal static class DownloadPolicy
{
    private static readonly HashSet<string> ExecutableExtensions = new(
        StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".ps1",
        ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".scr", ".com", ".pif", ".hta", ".cpl", ".msc", ".reg",
        ".inf", ".url", ".scf", ".msp", ".jar", ".dll", ".sys",
        // 4.0.24: shortcuts / ClickOnce launchers were missing.
        ".lnk", ".application", ".appref-ms"
    };

    public static bool NeedsConfirmation(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        string name = fileName.Trim().TrimEnd('.', ' ');
        // 4.0.24: an NTFS alternate-data-stream suffix
        // ("setup.exe:hidden") must not hide the real extension.
        int colon = name.LastIndexOf(':');
        if (colon > 0) name = name[..colon].TrimEnd('.', ' ');
        int dot = name.LastIndexOf('.');
        if (dot < 0) return false;
        return ExecutableExtensions.Contains(name[dot..]);
    }
}

/// <summary>Signal-only second cursor actions (stage 0). There is
/// deliberately no click/type action: the overlay can only point.</summary>
internal enum CursorAction { Show, Hide, Move, Ripple }

/// <summary>Overlay geometry (logical px at 96 DPI). The tip inset
/// must exceed the largest radius drawn around the tip (glow 34,
/// ripple up to 36) and the bitmap must extend past every drawn
/// extent, so alpha reaches 0 before all four edges. In 4.0.13 the
/// inset was 10 with a 34-radius glow: the glow was clipped at the
/// top/left edges and showed a straight gray border on fadhel's PC
/// (photo, 24 Dec 2026).</summary>
internal static class CursorGeometry
{
    public const int BaseSize = 128;
    public const int TipInset = 42;
    public const int GlowRadius = 34;
    public const int RippleMaxRadius = 36;
    // Farthest drawn point right/below the tip (arrow tail + stroke,
    // presence dot), logical px.
    public const int ArrowExtent = 38;

    /// <summary>True when no drawn element can touch any bitmap
    /// edge, so every edge pixel stays fully transparent.</summary>
    public static bool EdgesFullyTransparent =>
        TipInset > GlowRadius &&
        TipInset > RippleMaxRadius &&
        BaseSize - TipInset > GlowRadius &&
        BaseSize - TipInset > RippleMaxRadius &&
        BaseSize - TipInset > ArrowExtent;
}

/// <summary>One policy gate for every cursor request: known action,
/// coordinates inside the virtual desktop, nothing else. Coordinates
/// are physical pixels in virtual-desktop space.</summary>
internal static class CursorPolicy
{
    public static bool TryParse(string? name, out CursorAction action)
    {
        action = default;
        switch (name?.Trim().ToLowerInvariant())
        {
            case "show": action = CursorAction.Show; return true;
            case "hide": action = CursorAction.Hide; return true;
            case "move": action = CursorAction.Move; return true;
            case "ripple": action = CursorAction.Ripple; return true;
            default: return false;
        }
    }

    public static bool NeedsPoint(CursorAction action) =>
        action is CursorAction.Move;

    public static bool IsPointAllowed(int x, int y, RectI virtualDesktop) =>
        virtualDesktop.Width > 0 && virtualDesktop.Height > 0 &&
        x >= virtualDesktop.X && x < virtualDesktop.Right &&
        y >= virtualDesktop.Y && y < virtualDesktop.Bottom;
}

/// <summary>Temporary PowerShell script file. The file is written and
/// CLOSED before powershell.exe starts: holding it open with
/// DeleteOnClose made PowerShell fail with "being used by another
/// process" (live bug, 24 Dec 2026), because its reader does not
/// share delete access. The GUID name inside Mem's own data folder
/// (user-profile ACLs) plus delete-after-run keeps the window small;
/// the caller deletes in a finally block.</summary>
internal static class TempScriptFile
{
    public static string Write(string directory, string script)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory,
            $"mem-{Guid.NewGuid():N}.ps1");
        using (var stream = new FileStream(path, FileMode.CreateNew,
                   FileAccess.Write, FileShare.None))
        {
            byte[] bytes = new System.Text.UTF8Encoding(true)
                .GetBytes(script);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        } // closed here, before any reader opens it
        return path;
    }

    public static void DeleteQuietly(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); } catch { }
    }
}

/// <summary>Semantic UI action kinds (stage 1). There is still no
/// raw click/type: every action goes through a UIA pattern on an
/// element bound to one capture.</summary>
internal enum UiAction { Invoke, SetValue, Select }

internal enum UiDecision { Allow, Confirm, Block }

/// <summary>
/// One policy gate for every semantic UI action (stage 1), pure so
/// Mem.Tests can exercise it anywhere. Labels are block/confirm
/// signals only, never allow signals: an app can label a pay button
/// "Cancel", so absence of a bad label is not proof of safety — the
/// session, capture binding, audit and rate limits carry the rest.
/// Hard block: password fields, consent/payment/2FA controls, and
/// Mem's own process. Confirm (local dialog, every time, Enter
/// never approves): destructive or committing labels.
/// </summary>
internal static class UiPolicy
{
    // Substring phrases (long enough to be unambiguous).
    private static readonly string[] BlockPhrases =
    {
        "password", "passcode", "verification code", "one-time code",
        "one time code", "two-factor", "two factor", "authenticator",
        "checkout", "card number", "credit card", "debit card",
        "security code", "user account control", "windows security",
        "كلمة المرور", "رمز التحقق", "بطاقة الائتمان", "الدفع الآن"
    };

    // Whole-token words (short words that hide inside other words:
    // "pay" in "display", "pin" in "shipping").
    private static readonly string[] BlockWords =
    {
        "pay", "payment", "purchase", "buy", "cvv", "cvc", "otp",
        "2fa", "pin", "consent"
    };

    private static readonly string[] ConfirmPhrases =
    {
        "uninstall", "sign out", "log out", "shut down", "factory reset",
        "إلغاء التثبيت", "تسجيل الخروج"
    };

    private static readonly string[] ConfirmWords =
    {
        "delete", "remove", "format", "erase", "wipe", "destroy",
        "discard", "overwrite", "shutdown", "restart", "send",
        "submit", "post", "حذف", "إزالة", "تهيئة", "مسح", "إرسال"
    };

    private static bool ContainsPhrase(string text, string phrase) =>
        text.Contains(phrase, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsWord(string text, string word)
    {
        int start = 0;
        while (start < text.Length)
        {
            int at = text.IndexOf(word, start,
                StringComparison.OrdinalIgnoreCase);
            if (at < 0) return false;
            bool leftOk = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
            int end = at + word.Length;
            bool rightOk = end >= text.Length ||
                           !char.IsLetterOrDigit(text[end]);
            if (leftOk && rightOk) return true;
            start = at + 1;
        }
        return false;
    }

    /// <summary>Classify one element for one action. isOwnProcess and
    /// isPassword come from UIA/process identity, not from labels.</summary>
    public static UiDecision Classify(
        string? name, string? automationId, string? windowTitle,
        bool isPassword, bool isOwnProcess, UiAction action)
    {
        if (isOwnProcess) return UiDecision.Block;
        if (isPassword) return UiDecision.Block;
        string label = $"{name} {automationId}";
        string window = windowTitle ?? "";
        foreach (string phrase in BlockPhrases)
            if (ContainsPhrase(label, phrase) ||
                ContainsPhrase(window, phrase))
                return UiDecision.Block;
        foreach (string word in BlockWords)
            if (ContainsWord(label, word))
                return UiDecision.Block;
        // Writing into a field is committing when the field itself is
        // labelled for sending/submitting; plain fields stay allowed.
        foreach (string phrase in ConfirmPhrases)
            if (ContainsPhrase(label, phrase))
                return UiDecision.Confirm;
        foreach (string word in ConfirmWords)
            if (ContainsWord(label, word))
                return UiDecision.Confirm;
        return UiDecision.Allow;
    }

    /// <summary>Element ids are bound to one capture: "c{capture}-e{n}".
    /// A stale capture id never resolves.</summary>
    public static bool TryParseElementId(
        string? elementId, int currentCapture, out int index)
    {
        index = -1;
        if (string.IsNullOrWhiteSpace(elementId)) return false;
        string[] parts = elementId.Trim().Split('-');
        if (parts.Length != 2) return false;
        if (!parts[0].StartsWith('c') || !parts[1].StartsWith('e'))
            return false;
        if (!int.TryParse(parts[0][1..], out int capture) ||
            capture != currentCapture)
            return false;
        return int.TryParse(parts[1][1..], out index) && index >= 0;
    }
}

/// <summary>One detected monitor. Index is 1-based, primary first,
/// so "screen 1" is always the primary display and "screen 2" the
/// next one left-to-right/top-to-bottom. Bounds/work area are
/// physical pixels in virtual-desktop space.</summary>
internal sealed record MonitorInfo(
    int Index, RectI Bounds, RectI WorkArea, bool Primary, int Dpi)
{
    public int ScalePercent => Dpi * 100 / 96;
}

/// <summary>
/// Pure monitor logic: ordering, point-to-monitor lookup, and a
/// fingerprint so a monitor added/removed/rescaled during a session
/// is detected and stale element captures are refused instead of
/// acting on a layout that no longer exists.
/// </summary>
internal static class MonitorLogic
{
    /// <summary>Primary first, then by X then Y; assigns 1-based
    /// indexes. Input indexes are ignored.</summary>
    public static IReadOnlyList<MonitorInfo> Order(
        IEnumerable<MonitorInfo> monitors) =>
        monitors
            .OrderByDescending(m => m.Primary)
            .ThenBy(m => m.Bounds.X)
            .ThenBy(m => m.Bounds.Y)
            .Select((m, i) => m with { Index = i + 1 })
            .ToList();

    /// <summary>1-based index of the monitor containing the point,
    /// or null when the point is in a dead zone of the virtual
    /// desktop (between monitors of different heights/offsets).</summary>
    public static int? IndexForPoint(
        IReadOnlyList<MonitorInfo> monitors, int x, int y)
    {
        foreach (var m in monitors)
            if (x >= m.Bounds.X && x < m.Bounds.Right &&
                y >= m.Bounds.Y && y < m.Bounds.Bottom)
                return m.Index;
        return null;
    }

    public static bool IsPointOnAnyMonitor(
        IReadOnlyList<MonitorInfo> monitors, int x, int y) =>
        IndexForPoint(monitors, x, y) is not null;

    /// <summary>Stable fingerprint of the whole layout: count,
    /// bounds, primary flag and DPI per monitor.</summary>
    public static string Fingerprint(IReadOnlyList<MonitorInfo> monitors) =>
        string.Join(";", monitors.Select(m =>
            $"{m.Index}:{m.Bounds.X},{m.Bounds.Y}," +
            $"{m.Bounds.Width}x{m.Bounds.Height}," +
            $"{(m.Primary ? "P" : "-")},{m.Dpi}"));
}

/// <summary>Stage-2 synthetic pen actions. Click is a pen tap at
/// coordinates (the owner's mouse never moves); type/key are
/// injected keyboard input into the foreground window only.</summary>
internal enum PenAction { Click, Type, Key }

/// <summary>
/// One policy gate for the synthetic pen (stage 2), pure so tests
/// run anywhere. Hard block: Mem's own process, consent/credential
/// processes, and windows whose title carries consent/payment/2FA
/// signals (UiPolicy block phrases applied to the title). Keys are
/// an allowlist: editing/navigation keys and a few Ctrl editing
/// combos; Alt/Win combos, function-key shortcuts that close or
/// switch windows, and anything unlisted are refused, never
/// confirmed into existence. Enter is an explicit allowed key —
/// it still cannot approve a Mem dialog, because pen/keyboard
/// actions are hard-blocked while Mem is foreground and the dialog
/// itself defaults to Deny with no AcceptButton.
/// </summary>
internal static class PenPolicy
{
    public const int MaxTypeChars = 2000;

    private static readonly HashSet<string> BlockedProcesses = new(
        StringComparer.OrdinalIgnoreCase)
    { "consent", "CredentialUIBroker", "LogonUI" };

    public static bool IsBlockedProcess(string? processName) =>
        processName is not null && BlockedProcesses.Contains(processName);

    /// <summary>Window-level decision for any pen action.</summary>
    public static UiDecision ClassifyWindow(
        string? windowTitle, string? processName, bool isOwnProcess)
    {
        if (isOwnProcess || IsBlockedProcess(processName))
            return UiDecision.Block;
        // Reuse the stage-1 gate on the title alone: block phrases
        // (password, verification code, checkout, UAC...) block;
        // confirm words in a title do not confirm a coordinate
        // click, because the title is not the clicked control.
        var decision = UiPolicy.Classify(
            null, null, windowTitle, isPassword: false,
            isOwnProcess: false, UiAction.Invoke);
        return decision == UiDecision.Block
            ? UiDecision.Block : UiDecision.Allow;
    }

    /// <summary>Typed text: bounded, no control characters except
    /// newline/tab (sent as Enter/Tab presses).</summary>
    public static bool IsTypeTextAllowed(string? text) =>
        text is { Length: > 0 and <= MaxTypeChars } &&
        text.All(c => c is '\n' or '\t' || !char.IsControl(c));

    // Virtual-key codes for the allowlisted keys.
    private static readonly Dictionary<string, ushort> Keys = new(
        StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x0D, ["escape"] = 0x1B, ["tab"] = 0x09,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["space"] = 0x20,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27,
        ["down"] = 0x28, ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["ctrl+a"] = 0x41, ["ctrl+c"] = 0x43, ["ctrl+v"] = 0x56,
        ["ctrl+x"] = 0x58, ["ctrl+z"] = 0x5A, ["ctrl+y"] = 0x59,
        ["ctrl+s"] = 0x53, ["ctrl+f"] = 0x46,
        // 4.0.23 safe editing/navigation shortcuts only: no
        // Alt/Win, no F-keys, no close/switch combos.
        ["ctrl+b"] = 0x42, ["ctrl+i"] = 0x49, ["ctrl+u"] = 0x55,
        ["ctrl+d"] = 0x44, ["ctrl+l"] = 0x4C, ["ctrl+k"] = 0x4B,
        ["ctrl+home"] = 0x24, ["ctrl+end"] = 0x23,
        ["ctrl+left"] = 0x25, ["ctrl+right"] = 0x27,
        ["ctrl+backspace"] = 0x08, ["ctrl+delete"] = 0x2E,
        ["shift+tab"] = 0x09,
        ["shift+left"] = 0x25, ["shift+right"] = 0x27,
        ["shift+up"] = 0x26, ["shift+down"] = 0x28,
        ["shift+home"] = 0x24, ["shift+end"] = 0x23,
        ["ctrl+shift+z"] = 0x5A,
        ["ctrl+shift+left"] = 0x25, ["ctrl+shift+right"] = 0x27,
        ["ctrl+shift+home"] = 0x24, ["ctrl+shift+end"] = 0x23,
    };

    /// <summary>Parse an allowlisted key name. ctrl combos report
    /// needsCtrl; everything else (alt+f4, win, f-keys, bare
    /// letters) is refused.</summary>
    public static bool TryParseKey(
        string? name, out ushort virtualKey, out bool needsCtrl) =>
        TryParseKey(name, out virtualKey, out needsCtrl, out _);

    public static bool TryParseKey(
        string? name, out ushort virtualKey,
        out bool needsCtrl, out bool needsShift)
    {
        virtualKey = 0;
        needsCtrl = false;
        needsShift = false;
        if (string.IsNullOrWhiteSpace(name)) return false;
        string key = name.Trim().ToLowerInvariant();
        if (!Keys.TryGetValue(key, out virtualKey)) return false;
        needsCtrl = key.Contains("ctrl+", StringComparison.Ordinal);
        needsShift = key.Contains("shift+", StringComparison.Ordinal);
        return true;
    }

    /// <summary>Yield to the owner: if the last system input was
    /// very recent and was not our own injection, the owner is
    /// actively using the machine — abort instead of fighting him
    /// for the same window. Ticks are millisecond tick counts.</summary>
    public static bool ShouldYield(
        long nowTick, long lastInputTick, long lastOwnInputTick)
    {
        long age = nowTick - lastInputTick;
        if (age < 0 || age >= 700) return false;
        // Our own injection also updates last-input; ignore it.
        return Math.Abs(lastInputTick - lastOwnInputTick) > 150;
    }

    /// <summary>Occlusion verdict, pure: the window actually at the
    /// point (its root) must be the foreground window's root, or
    /// the tap would land on an occluder / background window.</summary>
    public static bool IsOcclusionClear(
        long foregroundRoot, long pointRoot) =>
        foregroundRoot != 0 && foregroundRoot == pointRoot;
}

/// <summary>Stage-3 explicit foreground actions. Unlike stage 2
/// (synthetic pen, owner's mouse never moves), these drive the real
/// mouse/keyboard via SendInput — which is why they exist only
/// behind a separate explicit local enable, per control session.</summary>
internal enum ForegroundAction
{ Enable, Disable, Status, Move, Click, Drag, Scroll, Type, Key }

/// <summary>
/// One policy gate for stage 3, pure so tests run anywhere.
/// - Enablement is bound to one control-session id: a new session
///   (or Stop) starts disabled, always; there is no stored setting.
/// - Window blocking is exactly the stage-2 gate (Mem's own window,
///   consent/credential processes, consent/password/payment/2FA
///   titles), so foreground input can never approve its own dialog.
/// - Buttons are left/right only; scroll is bounded; drag steps are
///   bounded; click/drag/scroll restore the owner's cursor position
///   afterwards (move deliberately leaves it where it was sent).
/// </summary>
internal static class ForegroundPolicy
{
    public const int MaxScrollDelta = 1200; // 10 wheel notches
    public const int MinDragSteps = 2;
    public const int MaxDragSteps = 40;
    public const int MaxClickCount = 3;
    public const int MaxDragWaypoints = 20;
    public const int MaxDragPathPoints = 240;

    /// <summary>True only when foreground mode was explicitly
    /// enabled for THIS session id.</summary>
    public static bool IsEnabled(int enabledSessionId, int sessionId) =>
        enabledSessionId > 0 && enabledSessionId == sessionId;

    public static bool NeedsPoint(ForegroundAction action) =>
        action is ForegroundAction.Move or ForegroundAction.Click
            or ForegroundAction.Drag or ForegroundAction.Scroll;

    public static bool NeedsEndPoint(ForegroundAction action) =>
        action is ForegroundAction.Drag;

    /// <summary>Occlusion must be clear for actions that act at a
    /// point; a bare move only repositions the cursor.</summary>
    public static bool NeedsOcclusion(ForegroundAction action) =>
        action is ForegroundAction.Click or ForegroundAction.Drag
            or ForegroundAction.Scroll;

    /// <summary>Click/drag/scroll put the owner's cursor back where
    /// it was; move is the one action whose point is the result.</summary>
    public static bool RestoresCursor(ForegroundAction action) =>
        action is ForegroundAction.Click or ForegroundAction.Drag
            or ForegroundAction.Scroll;

    public static bool TryParseButton(
        string? name, out bool rightButton)
    {
        rightButton = false;
        switch (name?.Trim().ToLowerInvariant())
        {
            case null or "" or "left": return true;
            case "right": rightButton = true; return true;
            default: return false;
        }
    }

    public static bool IsScrollDeltaAllowed(int delta) =>
        delta != 0 && Math.Abs(delta) <= MaxScrollDelta;

    /// <summary>Vertical and/or horizontal wheel: at least one
    /// axis non-zero, each bounded (4.0.23 horizontal scroll).</summary>
    public static bool IsScrollAllowed(int delta, int deltaX) =>
        (delta != 0 || deltaX != 0) &&
        Math.Abs(delta) <= MaxScrollDelta &&
        Math.Abs(deltaX) <= MaxScrollDelta;

    public static bool IsClickCountAllowed(int count) =>
        count is >= 1 and <= MaxClickCount;

    /// <summary>Expand a precise drag path (start, waypoints...,
    /// end) into interpolated points: smoothstep easing per
    /// segment, every waypoint hit exactly, total bounded.
    /// Returns empty when the path is invalid/too long.</summary>
    public static List<(int X, int Y)> ExpandDragPath(
        IReadOnlyList<(int X, int Y)> path)
    {
        var result = new List<(int X, int Y)>();
        if (path.Count < 2 || path.Count > MaxDragWaypoints + 2)
            return result;
        result.Add(path[0]);
        for (int seg = 1; seg < path.Count; seg++)
        {
            var (fx, fy) = path[seg - 1];
            var (tx, ty) = path[seg];
            int steps = DragSteps(fx, fy, tx, ty);
            for (int step = 1; step <= steps; step++)
            {
                if (result.Count >= MaxDragPathPoints)
                    return new List<(int X, int Y)>();
                double t = (double)step / steps;
                double eased = t * t * (3 - 2 * t); // smoothstep
                result.Add(step == steps ? (tx, ty) :
                    ((int)Math.Round(fx + (tx - fx) * eased),
                     (int)Math.Round(fy + (ty - fy) * eased)));
            }
        }
        return result;
    }

    /// <summary>Drag interpolation steps: roughly one per 40px,
    /// clamped so a short drag still moves and a cross-screen drag
    /// stays time-bounded.</summary>
    public static int DragSteps(int fromX, int fromY, int toX, int toY)
    {
        double distance = Math.Sqrt(
            Math.Pow(toX - fromX, 2) + Math.Pow(toY - fromY, 2));
        return Math.Clamp(
            (int)Math.Ceiling(distance / 40.0),
            MinDragSteps, MaxDragSteps);
    }

    /// <summary>Point at step/steps along a drag (step 0 = start,
    /// step == steps = end, exact).</summary>
    public static (int X, int Y) DragPointAt(
        int fromX, int fromY, int toX, int toY, int step, int steps)
    {
        if (steps <= 0 || step >= steps) return (toX, toY);
        if (step <= 0) return (fromX, fromY);
        double t = (double)step / steps;
        return ((int)Math.Round(fromX + (toX - fromX) * t),
                (int)Math.Round(fromY + (toY - fromY) * t));
    }

    /// <summary>Restore only if the cursor is still where we left
    /// it (within a couple of px): if the owner grabbed the mouse
    /// meanwhile, his position wins and we never yank it back.</summary>
    public static bool ShouldRestoreAt(
        int currentX, int currentY, int leftAtX, int leftAtY) =>
        Math.Abs(currentX - leftAtX) <= 2 &&
        Math.Abs(currentY - leftAtY) <= 2;

    /// <summary>Owner-fight detection during a drag: the cursor is
    /// far from where our last injected move put it, so a physical
    /// hand is on the mouse — abort and release the button.</summary>
    public static bool OwnerFighting(
        int currentX, int currentY, int expectedX, int expectedY) =>
        Math.Abs(currentX - expectedX) > 30 ||
        Math.Abs(currentY - expectedY) > 30;

    /// <summary>Normalize a physical coordinate to the 0..65535
    /// absolute range SendInput expects over the virtual desktop.</summary>
    public static int NormalizeAbsolute(
        int value, int virtualOrigin, int virtualSize)
    {
        if (virtualSize <= 1) return 0;
        double t = (double)(value - virtualOrigin) / (virtualSize - 1);
        return (int)Math.Round(Math.Clamp(t, 0.0, 1.0) * 65535.0);
    }

    /// <summary>Same hard block as stage 2: consent, credential,
    /// password, payment and 2FA windows are never driven.</summary>
    public static UiDecision ClassifyWindow(
        string? windowTitle, string? processName, bool isOwnProcess) =>
        PenPolicy.ClassifyWindow(windowTitle, processName, isOwnProcess);
}

/// <summary>
/// Pure paint guards for owner-drawn controls (4.0.21 red-X fix).
/// GDI+ DrawString throws ArgumentException ("Parameter is not
/// valid") for a disposed/invalid font or a negative-size layout
/// rectangle, and WinForms then paints the red-X placeholder.
/// These helpers keep every rectangle non-negative and reject font
/// specs that cannot produce a valid GDI+ font, so painting can
/// fall back instead of crashing.
/// </summary>
public static class PaintGeometry
{
    /// <summary>Radio caption rectangle: starts after the circle,
    /// width/height clamped at zero (never negative, even for a
    /// zero-size or mid-layout control).</summary>
    public static (float X, float Y, float Width, float Height)
        RadioTextRect(float controlWidth, float controlHeight,
            float dpiScale)
    {
        float scale = float.IsFinite(dpiScale) && dpiScale > 0
            ? dpiScale : 1f;
        float x = 14f * scale + 6f * scale;
        float width = Math.Max(0f,
            (float.IsFinite(controlWidth) ? controlWidth : 0f) - x);
        float height = Math.Max(0f,
            float.IsFinite(controlHeight) ? controlHeight : 0f);
        return (x, 0f, width, height);
    }

    /// <summary>True only for a font spec GDI+ can honour.</summary>
    public static bool IsValidFontSpec(string? family, float size) =>
        !string.IsNullOrWhiteSpace(family) &&
        float.IsFinite(size) && size > 0f && size <= 200f;
}
