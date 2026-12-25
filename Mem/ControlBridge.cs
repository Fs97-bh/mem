using System.Diagnostics;
using System.IO;
using System.Drawing.Imaging;
using System.Net;
using System.Runtime.InteropServices;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Mem;

internal enum ControlState { Off, Waiting, On }

/// <summary>
/// Temporary-permission control bridge.
///
/// Security model:
/// - Off by default: no listener, no port, no stored secret at startup.
/// - Started only locally from the UI/tray for 15/30/60 minutes.
/// - Listens ONLY on this machine's Tailscale address (100.64.0.0/10),
///   port 8765. Never on 0.0.0.0 or a LAN address.
/// - First pairing needs local approval; then a random session secret
///   lives in memory only and is bound to the paired source address.
/// - Command execution needs local confirmation showing the exact command.
///   With "reduce confirmations" on (default), execution is approved once
///   per session — that exemption means broad control until the session
///   ends, and it is granted ONLY by approving an execution request.
///   Approving an open/launch/write-new-file grants a separate, narrower
///   exemption and never unlocks execution. Both reset per session.
/// - Every action is written to the local audit log without secrets or
///   script/file contents.
/// </summary>
internal sealed class ControlBridge : IDisposable
{
    public const int Port = 8765;
    private const int MaxBodyBytes = 1024 * 1024;
    private const int MaxWriteBodyBytes = 16 * 1024 * 1024;
    private const int MaxReadFileBytes = 4 * 1024 * 1024;
    private const int MaxListEntries = 1000;
    private const int MaxHeaderBytes = 64 * 1024;
    private const int MaxOutputChars = 2 * 1024 * 1024;
    private const int MaxTimeoutMs = 900_000;

    private readonly object _gate = new();
    private readonly AuditLog _audit;
    private readonly SemaphoreSlim _promptGate = new(1, 1);
    private readonly SemaphoreSlim _clientGate = new(16, 16);
    private readonly HashSet<Process> _running = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private bool _active;
    private int _generation;      // timer generation: changes on start/stop/extend
    private int _sessionId;       // session identity: changes only on start/stop
    private DateTimeOffset _expiresAt;
    private IPAddress? _listenAddress;
    private string? _secret;
    private IPAddress? _pairedSource;
    private bool _pairingInProgress;
    private readonly SessionExemptions _exemptions = new();
    private readonly PairingRateLimiter _pairLimiter = new();
    // Per-action budgets for privacy-sensitive reads (per minute).
    private readonly SlidingWindowLimiter _screenshotLimiter = new(60, TimeSpan.FromMinutes(1));
    private readonly SlidingWindowLimiter _fileReadLimiter = new(120, TimeSpan.FromMinutes(1));
    private readonly SlidingWindowLimiter _processLimiter = new(60, TimeSpan.FromMinutes(1));
    private readonly SlidingWindowLimiter _infoLimiter = new(60, TimeSpan.FromMinutes(1));
    private readonly SlidingWindowLimiter _cursorLimiter = new(600, TimeSpan.FromMinutes(1));
    private readonly SlidingWindowLimiter _uiCaptureLimiter = new(60, TimeSpan.FromMinutes(1));
    private readonly SlidingWindowLimiter _uiActionLimiter = new(120, TimeSpan.FromMinutes(1));
    private readonly SemanticUi _semanticUi = new();
    private readonly SlidingWindowLimiter _penLimiter = new(120, TimeSpan.FromMinutes(1));
    private readonly SlidingWindowLimiter _foregroundLimiter = new(120, TimeSpan.FromMinutes(1));
    private readonly SemaphoreSlim _foregroundGate = new(1, 1);
    // Stage-3 enablement, bound to one session id; 0 = disabled.
    // Reset on every Start/Stop: never stored, never carried over.
    private int _foregroundEnabledSession;
    private long _lastOwnInputTick;
    private string? _monitorFingerprint;
    private string? _captureMonitorFingerprint;
    private DateTimeOffset _lastCursorAudit = DateTimeOffset.MinValue;
    private DateTimeOffset _lastActivity;
    private readonly AuditFailureAggregator _failureAudit = new();
    private string? _lastFailure;
    private bool _warnedTwoMinutes;

    /// <summary>Ask the user locally to approve pairing from this source. True = allow.</summary>
    public Func<IPAddress, Task<bool>>? PairApprovalRequested { get; set; }

    /// <summary>Ask the user locally to confirm an exact command. (title, message, detail) -> allow.</summary>
    public Func<string, string, string, Task<bool>>? ConfirmRequested { get; set; }

    /// <summary>Whether execution confirmations are reduced to once per session.</summary>
    public Func<bool> ReduceConfirmations { get; set; } = () => true;

    /// <summary>Signal-only second cursor (stage 0): the UI shows,
    /// hides, moves, or ripples a presentational overlay. It never
    /// clicks, types, or moves the owner's mouse. (action, x, y) ->
    /// handled. Called on a background thread; the UI marshals.</summary>
    public Func<CursorAction, int?, int?, bool>? CursorRequested { get; set; }

    /// <summary>Whether Mem itself runs elevated; shown as a warning in
    /// every confirmation dialog so approval is never uninformed.</summary>
    public Func<bool> IsAdministrator { get; set; } = () => false;

    /// <summary>Last visible bridge failure (accept loop death, audit
    /// outage), or null. The UI surfaces this instead of a false "On".</summary>
    public string? LastFailure
    {
        get { lock (_gate) return _lastFailure; }
    }

    public bool AuditHealthy => _audit.Healthy;

    private bool WriteAudit(string eventName,
        params (string Key, object? Value)[] fields) =>
        _audit.Write(eventName, fields);

    /// <summary>Aggregated failure audit: floods fold into a suppressed
    /// count instead of rotating evidence out of the log.</summary>
    private void WriteFailureAudit(string key, string eventName,
        params (string Key, object? Value)[] fields)
    {
        if (!_failureAudit.ShouldWrite(key, DateTimeOffset.Now,
                out int suppressed))
            return;
        if (suppressed > 0)
            fields = fields.Append(("suppressed", suppressed)).ToArray();
        _audit.Write(eventName, fields);
    }

    /// <summary>Raised (on a background thread) whenever visible state may have changed.</summary>
    public event Action? StateChanged;

    public ControlBridge(AuditLog audit) => _audit = audit;

    // ---------- state snapshots ----------

    public ControlState State
    {
        get
        {
            lock (_gate)
            {
                if (!_active) return ControlState.Off;
                return _pairedSource is null ? ControlState.Waiting : ControlState.On;
            }
        }
    }

    public TimeSpan Remaining
    {
        get
        {
            lock (_gate)
            {
                if (!_active) return TimeSpan.Zero;
                return SessionTiming.Remaining(DateTimeOffset.Now, _expiresAt);
            }
        }
    }

    public DateTimeOffset? ExpiresAt
    {
        get { lock (_gate) return _active ? _expiresAt : null; }
    }

    public IPAddress? ListenAddress
    {
        get { lock (_gate) return _active ? _listenAddress : null; }
    }

    /// <summary>Atomically marks the two-minute warning as shown. True only once per approach.</summary>
    public bool TryMarkTwoMinuteWarning()
    {
        lock (_gate)
        {
            if (!_active || _warnedTwoMinutes) return false;
            var left = _expiresAt - DateTimeOffset.Now;
            if (left <= TimeSpan.Zero || left > TimeSpan.FromMinutes(2)) return false;
            _warnedTwoMinutes = true;
            return true;
        }
    }

    // ---------- session lifecycle ----------

    /// <summary>Starts a session. Returns null on success, or an English error message.</summary>
    public string? Start(int minutes)
    {
        if (minutes is not (15 or 30 or 60))
            return "Session length must be 15, 30, or 60 minutes.";

        var address = FindTailscaleAddress();
        if (address is null)
        {
            _audit.Write("session_start_refused", ("reason", "no_tailscale_address"));
            return "No Tailscale adapter address (100.x) was found on this PC. " +
                   "Make sure Tailscale is installed, signed in, and connected, then try again.";
        }

        TcpListener listener;
        CancellationTokenSource cts;
        int generation;
        DateTimeOffset expiresAt;
        lock (_gate)
        {
            if (_active) return "Control is already on. Stop it first if you want a new session.";
            listener = new TcpListener(address, Port);
            try
            {
                listener.Start();
            }
            catch (SocketException ex)
            {
                try { listener.Stop(); } catch { }
                return $"Could not listen on {address}:{Port}. {ex.Message}";
            }
            cts = new CancellationTokenSource();
            _listener = listener;
            _cts = cts;
            _active = true;
            _generation++;
            _sessionId++;
            generation = _generation;
            _listenAddress = address;
            _expiresAt = DateTimeOffset.Now.AddMinutes(minutes);
            expiresAt = _expiresAt;
            _secret = null;
            _pairedSource = null;
            _pairingInProgress = false;
            _exemptions.Reset();
            _foregroundEnabledSession = 0;
            _warnedTwoMinutes = false;
            _lastActivity = DateTimeOffset.Now;
        }

        _pairLimiter.Reset();
        _screenshotLimiter.Reset();
        _fileReadLimiter.Reset();
        _processLimiter.Reset();
        _infoLimiter.Reset();
        _cursorLimiter.Reset();
        _uiCaptureLimiter.Reset();
        _uiActionLimiter.Reset();
        _penLimiter.Reset();
        _foregroundLimiter.Reset();
        _semanticUi.Clear();
        lock (_gate) _lastFailure = null;
        if (!WriteAudit("session_started",
                ("minutes", minutes),
                ("listenAddress", address.ToString()),
                ("port", Port),
                ("expiresAt", expiresAt.ToString("o"))))
        {
            // Never serve a session we cannot audit.
            Stop("audit_unavailable");
            return "The audit log could not be written, so control was " +
                   "not started. Check the Mem data folder and disk space.";
        }
        _ = AcceptLoopAsync(listener, cts.Token);
        ScheduleExpiry(generation, expiresAt);
        StateChanged?.Invoke();
        return null;
    }

    /// <summary>Extends by 15 minutes, capped at 60 minutes remaining. No re-pairing.</summary>
    public bool Extend()
    {
        int generation;
        DateTimeOffset expiresAt;
        lock (_gate)
        {
            if (!_active) return false;
            var now = DateTimeOffset.Now;
            var extendedOrNull = SessionTiming.Extend(now, _expiresAt);
            if (extendedOrNull is null) return false;
            var extended = extendedOrNull.Value;
            _expiresAt = extended;
            expiresAt = extended;
            if (expiresAt - now > TimeSpan.FromMinutes(2))
                _warnedTwoMinutes = false;
            _generation++;
            generation = _generation;
        }
        _audit.Write("session_extended", ("expiresAt", expiresAt.ToString("o")));
        ScheduleExpiry(generation, expiresAt);
        StateChanged?.Invoke();
        return true;
    }

    public void Stop(string reason)
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (!_active) return;
            _active = false;
            _generation++;
            _sessionId++;
            _secret = null;
            _pairedSource = null;
            _pairingInProgress = false;
            _exemptions.Reset();
            _foregroundEnabledSession = 0;
            _warnedTwoMinutes = false;
            listener = _listener;
            cts = _cts;
            _listener = null;
            _cts = null;
            _listenAddress = null;
        }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
        try { listener?.Stop(); } catch { }
        // Immediate stop also kills any command still running.
        Process[] running;
        lock (_gate) running = _running.ToArray();
        foreach (var process in running)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
        }
        _audit.Write(reason == "expired" ? "session_expired" : "session_stopped",
            ("reason", reason));
        // Element references die with the session, instantly.
        _semanticUi.Clear();
        // The second cursor dies with the session, instantly.
        try { CursorRequested?.Invoke(CursorAction.Hide, null, null); }
        catch { }
        StateChanged?.Invoke();
    }

    private void ScheduleExpiry(int generation, DateTimeOffset expiresAt)
    {
        _ = Task.Run(async () =>
        {
            // Wake periodically: expiry, plus idle invalidation — a
            // paired session with no authorized activity for
            // IdlePolicy.MaxIdle stops itself (lock/sleep stop it
            // from the UI side). A stale timer from before an
            // extension (different generation) must never stop it.
            while (true)
            {
                var delay = expiresAt - DateTimeOffset.Now;
                if (delay > TimeSpan.FromSeconds(30))
                    delay = TimeSpan.FromSeconds(30);
                if (delay > TimeSpan.Zero)
                {
                    try { await Task.Delay(delay); } catch { return; }
                }
                string? stopReason = null;
                lock (_gate)
                {
                    if (!_active || _generation != generation) return;
                    var now = DateTimeOffset.Now;
                    if (now >= _expiresAt) stopReason = "expired";
                    else if (_pairedSource is not null &&
                             IdlePolicy.IsIdleTooLong(_lastActivity, now))
                        stopReason = "idle_timeout";
                }
                if (stopReason is not null)
                {
                    Stop(stopReason);
                    return;
                }
            }
        });
    }

    public void Dispose()
    {
        Stop("app_exit");
        // _promptGate/_clientGate are deliberately not disposed: handler
        // tasks may still be waiting on them during shutdown, and the
        // process is exiting anyway.
    }

    // ---------- Tailscale address ----------

    /// <summary>
    /// The address of an actual Tailscale adapter only. There is no
    /// CGNAT fallback: binding to some other 100.64/10 interface (ISP
    /// CGNAT, another VPN) would send the session secret over plain
    /// HTTP outside WireGuard while claiming "Tailscale only".
    /// </summary>
    internal static IPAddress? FindTailscaleAddress()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            bool isTailscale =
                nic.Name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                nic.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase);
            if (!isTailscale) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                var addr = unicast.Address;
                if (addr.AddressFamily != AddressFamily.InterNetwork) continue;
                byte[] b = addr.GetAddressBytes();
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return addr;
            }
        }
        return null;
    }

    // ---------- HTTP server (minimal, TcpListener) ----------

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) break; // normal stop
                // The accept loop died while the UI would still say
                // "On": stop the session, audit it, and surface it.
                lock (_gate)
                    _lastFailure = "Control stopped: the connection " +
                                   $"listener failed ({ex.GetType().Name}).";
                WriteAudit("accept_loop_failed",
                    ("error", ex.GetType().Name));
                Stop("accept_loop_failed");
                break;
            }
            if (!_clientGate.Wait(0, CancellationToken.None))
            {
                client.Dispose(); // too many concurrent connections
                continue;
            }
            // Deliberately not the accept-loop token: an accepted
            // client finishes its request even as the loop stops.
            _ = Task.Run(async () =>
            {
                try { await HandleClientAsync(client); }
                finally { _clientGate.Release(); }
            }, CancellationToken.None);
        }
    }

    private sealed record Request(
        string Method, string Path, Dictionary<string, string> Headers, byte[] Body,
        bool Oversized = false);

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (remote is null) return;
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            try
            {
                client.ReceiveTimeout = 30_000;
                client.SendTimeout = 30_000;
                using var stream = client.GetStream();
                using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var request = await ReadRequestAsync(stream, readCts.Token);
                if (request is null)
                {
                    await WriteResponseAsync(stream, 400, Error("Bad request."));
                    return;
                }
                var (status, payload) = await RouteAsync(request, remote);
                await WriteResponseAsync(stream, status,
                        (Dictionary<string, object?>)payload);
            }
            catch
            {
                // Client vanished or timed out; nothing useful to send.
            }
        }
    }

    private static async Task<Request?> ReadRequestAsync(NetworkStream stream, CancellationToken token)
    {
        // Read headers up to the blank line, with a hard size cap.
        var headerBytes = new List<byte>();
        var buffer = new byte[8192];
        int headerEnd = -1;
        while (headerEnd < 0)
        {
            int read = await stream.ReadAsync(buffer, token);
            if (read == 0) return null;
            for (int i = 0; i < read; i++) headerBytes.Add(buffer[i]);
            if (headerBytes.Count > MaxHeaderBytes) return null;
            headerEnd = IndexOfHeaderEnd(headerBytes);
        }

        string headerText = Encoding.ASCII.GetString(headerBytes.Take(headerEnd).ToArray());
        var head = HttpRequestParser.ParseHead(headerText);
        if (head is null) return null;
        if (head.Chunked)
            return null; // our clients always send Content-Length
        string method = head.Method;
        string path = head.Path;
        var headers = head.Headers;
        int contentLength = head.ContentLength;
        if (contentLength > MaxWriteBodyBytes)
            return new Request(method, path, headers, Array.Empty<byte>(), Oversized: true);

        // Expect: 100-continue is never answered: replying before
        // routing/authentication would let an unauthenticated caller
        // drive the exchange. Our clients send the body directly;
        // a client that waits for 100 simply times out on read.

        // Body bytes already read past the header terminator.
        var body = new List<byte>();
        int bodyStart = headerEnd + 4;
        for (int i = bodyStart; i < headerBytes.Count && body.Count < contentLength; i++)
            body.Add(headerBytes[i]);
        while (body.Count < contentLength)
        {
            int read = await stream.ReadAsync(buffer, token);
            if (read == 0) break;
            int take = Math.Min(read, contentLength - body.Count);
            for (int i = 0; i < take; i++) body.Add(buffer[i]);
        }
        if (body.Count < contentLength) return null;

        return new Request(method, path, headers, body.ToArray());
    }

    private static int IndexOfHeaderEnd(List<byte> bytes)
    {
        for (int i = 0; i + 3 < bytes.Count; i++)
        {
            if (bytes[i] == (byte)'\r' && bytes[i + 1] == (byte)'\n' &&
                bytes[i + 2] == (byte)'\r' && bytes[i + 3] == (byte)'\n')
                return i;
        }
        return -1;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int status,
        Dictionary<string, object?> payload)
    {
        string reason = status switch
        {
            200 => "OK", 400 => "Bad Request", 401 => "Unauthorized",
            403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed",
            409 => "Conflict", 413 => "Payload Too Large", 429 => "Too Many Requests",
            500 => "Internal Server Error",
            _ => "Error"
        };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload,
            MemJsonCompactContext.Default.DictionaryStringObject);
        string head = $"HTTP/1.1 {status} {reason}\r\n" +
                      "Content-Type: application/json; charset=utf-8\r\n" +
                      $"Content-Length: {body.Length}\r\n" +
                      "Cache-Control: no-store\r\n" +
                      "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static Dictionary<string, object?> Ok(object? data) => new Dictionary<string, object?>
    {
        ["ok"] = true,
        ["data"] = data
    };

    private static Dictionary<string, object?> Error(string message) => new Dictionary<string, object?>
    {
        ["ok"] = false,
        ["error"] = message
    };

    // ---------- routing ----------

    private async Task<(int Status, object Payload)> RouteAsync(Request req, IPAddress remote)
    {
        string path = req.Path.TrimEnd('/');
        if (path.Length == 0) path = "/";

        // Browser-origin defense, before anything else (including
        // /health and /pair): a page in the owner's browser carries
        // Origin/Referer and a Host that is not our Tailscale
        // address; our own clients carry neither Origin nor Referer
        // and address the listener by its exact IP:port.
        if (OriginHostGuard.HasBrowserOrigin(req.Headers))
        {
            WriteFailureAudit($"browser_origin:{remote}", "browser_origin_rejected",
                ("source", remote.ToString()), ("path", path));
            return (403, Error("Browser-origin requests are not accepted."));
        }
        string? listen;
        lock (_gate) listen = _listenAddress?.ToString();
        if (listen is null ||
            !OriginHostGuard.IsHostAllowed(req.Headers, listen, Port))
        {
            WriteFailureAudit($"bad_host:{remote}", "bad_host_rejected",
                ("source", remote.ToString()), ("path", path));
            return (403, Error("Host header does not match this listener."));
        }

        // Lazy expiry: never serve an expired session even if the timer lags.
        bool expired;
        lock (_gate) expired = _active && DateTimeOffset.Now >= _expiresAt;
        if (expired)
        {
            Stop("expired");
            return (403, Error("Control session has expired."));
        }

        try
        {
            return (req.Method, path) switch
            {
                ("GET", "/health") => Health(),
                ("POST", "/pair") => await PairAsync(req, remote),
                ("GET", "/info") => Authorized(req, remote, Info),
                ("GET", "/log") => Authorized(req, remote, Log),
                ("GET", "/screen/screenshot") => Authorized(req, remote, Screenshot),
                ("GET", "/screen/monitors") => Authorized(req, remote, Monitors),
                ("POST", "/exec/powershell") => await AuthorizedAsync(req, remote,
                    () => ExecPowerShellAsync(req)),
                ("POST", "/exec/run") => await AuthorizedAsync(req, remote,
                    () => ExecRunAsync(req)),
                ("POST", "/files/list") => Authorized(req, remote, () => FilesList(req)),
                ("POST", "/files/read") => Authorized(req, remote, () => FilesRead(req)),
                ("POST", "/files/write") => await AuthorizedAsync(req, remote,
                    () => FilesWriteAsync(req)),
                ("POST", "/files/move") => await AuthorizedAsync(req, remote,
                    () => FilesMoveAsync(req)),
                ("POST", "/files/delete") => await AuthorizedAsync(req, remote,
                    () => FilesDeleteAsync(req)),
                ("POST", "/files/trash") => await AuthorizedAsync(req, remote,
                    () => FilesTrashAsync(req)),
                ("POST", "/files/open") => await AuthorizedAsync(req, remote,
                    () => FilesOpenAsync(req)),
                ("POST", "/apps/launch") => await AuthorizedAsync(req, remote,
                    () => AppsLaunchAsync(req)),
                ("GET", "/apps/processes") => Authorized(req, remote, AppsProcesses),
                ("POST", "/apps/close") => await AuthorizedAsync(req, remote,
                    () => AppsCloseAsync(req, kill: false)),
                ("POST", "/apps/kill") => await AuthorizedAsync(req, remote,
                    () => AppsCloseAsync(req, kill: true)),
                ("POST", "/cursor/show") => Authorized(req, remote,
                    () => Cursor(req, CursorAction.Show)),
                ("POST", "/cursor/hide") => Authorized(req, remote,
                    () => Cursor(req, CursorAction.Hide)),
                ("POST", "/cursor/move") => Authorized(req, remote,
                    () => Cursor(req, CursorAction.Move)),
                ("POST", "/cursor/ripple") => Authorized(req, remote,
                    () => Cursor(req, CursorAction.Ripple)),
                ("POST", "/ui/elements") => Authorized(req, remote, UiElements),
                ("POST", "/ui/invoke") => await AuthorizedAsync(req, remote,
                    () => UiActionAsync(req, UiAction.Invoke)),
                ("POST", "/ui/set-value") => await AuthorizedAsync(req, remote,
                    () => UiActionAsync(req, UiAction.SetValue)),
                ("POST", "/ui/select") => await AuthorizedAsync(req, remote,
                    () => UiActionAsync(req, UiAction.Select)),
                ("POST", "/cursor/click") => await AuthorizedAsync(req, remote,
                    () => PenActionAsync(req, PenAction.Click)),
                ("POST", "/cursor/type") => await AuthorizedAsync(req, remote,
                    () => PenActionAsync(req, PenAction.Type)),
                ("POST", "/cursor/key") => await AuthorizedAsync(req, remote,
                    () => PenActionAsync(req, PenAction.Key)),
                ("POST", "/cursor/foreground/enable") =>
                    await AuthorizedAsync(req, remote,
                        ForegroundEnableAsync),
                ("POST", "/cursor/foreground/disable") =>
                    Authorized(req, remote, ForegroundDisable),
                ("POST", "/cursor/foreground/status") =>
                    Authorized(req, remote, ForegroundStatus),
                ("POST", "/cursor/foreground/move") =>
                    await AuthorizedAsync(req, remote,
                        () => ForegroundActionAsync(
                            req, ForegroundAction.Move)),
                ("POST", "/cursor/foreground/click") =>
                    await AuthorizedAsync(req, remote,
                        () => ForegroundActionAsync(
                            req, ForegroundAction.Click)),
                ("POST", "/cursor/foreground/drag") =>
                    await AuthorizedAsync(req, remote,
                        () => ForegroundActionAsync(
                            req, ForegroundAction.Drag)),
                ("POST", "/cursor/foreground/scroll") =>
                    await AuthorizedAsync(req, remote,
                        () => ForegroundActionAsync(
                            req, ForegroundAction.Scroll)),
                ("POST", "/cursor/foreground/type") =>
                    await AuthorizedAsync(req, remote,
                        () => ForegroundActionAsync(
                            req, ForegroundAction.Type)),
                ("POST", "/cursor/foreground/key") =>
                    await AuthorizedAsync(req, remote,
                        () => ForegroundActionAsync(
                            req, ForegroundAction.Key)),
                _ when path is "/health" or "/pair" or "/info" or "/log"
                        or "/screen/screenshot" or "/screen/monitors"
                        or "/exec/powershell" or "/exec/run"
                        or "/files/list" or "/files/read" or "/files/write"
                        or "/files/move" or "/files/delete" or "/files/trash"
                        or "/files/open" or "/apps/launch" or "/apps/processes"
                        or "/apps/close" or "/apps/kill"
                        or "/cursor/show" or "/cursor/hide"
                        or "/cursor/move" or "/cursor/ripple"
                        or "/ui/elements" or "/ui/invoke"
                        or "/ui/set-value" or "/ui/select"
                        or "/cursor/click" or "/cursor/type"
                        or "/cursor/key"
                        or "/cursor/foreground/enable"
                        or "/cursor/foreground/disable"
                        or "/cursor/foreground/status"
                        or "/cursor/foreground/move"
                        or "/cursor/foreground/click"
                        or "/cursor/foreground/drag"
                        or "/cursor/foreground/scroll"
                        or "/cursor/foreground/type"
                        or "/cursor/foreground/key"
                    => (405, Error("Method not allowed.")),
                _ => (404, Error("Not found."))
            };
        }
        catch (Exception ex)
        {
            WriteFailureAudit($"request_error:{path}", "request_error",
                ("path", path), ("error", ex.GetType().Name));
            return (500, Error("Internal error."));
        }
    }

    private static (int, object) Health() =>
        // Unauthenticated, so it reveals nothing about the session:
        // no control state, pairing, expiry, or audit health.
        (200, Ok(new Dictionary<string, object?> { ["status"] = "ok" }));

    private async Task<(int, object)> PairAsync(Request req, IPAddress remote)
    {
        if (req.Oversized || req.Body.Length > MaxBodyBytes)
            return (413, Error("Request body too large."));

        int generation;
        lock (_gate)
        {
            if (!_active) return (403, Error("Control is off."));
            if (_pairedSource is not null)
            {
                if (_pairedSource.Equals(remote))
                {
                    return (200, Ok(new Dictionary<string, object?>
                    {
                        ["paired"] = true,
                        ["expiresAt"] = _expiresAt.ToString("o")
                    }));
                }
                WriteFailureAudit($"pair_rejected:{remote}", "pair_rejected",
                    ("source", remote.ToString()),
                    ("reason", "different_source_already_paired"));
                return (403, Error("Another source is already paired for this session."));
            }
            if (_pairingInProgress)
                return (409, Error("A pairing request is already waiting for local approval."));
            int retryAfter = _pairLimiter.RetryAfterSeconds(DateTimeOffset.Now);
            if (retryAfter > 0)
            {
                WriteFailureAudit($"pair_rate_limited:{remote}",
                    "pair_rate_limited", ("source", remote.ToString()),
                    ("retryAfterSeconds", retryAfter));
                return (429, Error(
                    $"Too many pairing requests. Try again in {retryAfter} seconds."));
            }
            _pairLimiter.RecordPrompt(DateTimeOffset.Now);
            _pairingInProgress = true;
            generation = _sessionId;
        }
        StateChanged?.Invoke();

        bool approved = false;
        try
        {
            await _promptGate.WaitAsync();
            try
            {
                if (PairApprovalRequested is not null)
                    approved = await PairApprovalRequested(remote);
            }
            finally
            {
                _promptGate.Release();
            }
        }
        catch
        {
            approved = false;
        }

        string? secret = null;
        DateTimeOffset expiresAt;
        lock (_gate)
        {
            if (_sessionId == generation) _pairingInProgress = false;
            expiresAt = _expiresAt;
            if (!_active || _sessionId != generation || DateTimeOffset.Now >= _expiresAt)
            {
                _audit.Write("pair_rejected", ("source", remote.ToString()),
                    ("reason", "session_changed"));
                StateChanged?.Invoke();
                return (403, Error("Control session ended before pairing completed."));
            }
            if (!approved)
            {
                _pairLimiter.RecordDenial(DateTimeOffset.Now);
                _audit.Write("pair_denied", ("source", remote.ToString()));
                StateChanged?.Invoke();
                return (403, Error("Pairing was denied locally."));
            }
            secret = Base64Url(RandomNumberGenerator.GetBytes(32));
            _secret = secret;
            _pairedSource = remote;
            _lastActivity = DateTimeOffset.Now;
            _exemptions.Reset();
        }
        if (!WriteAudit("pair_approved", ("source", remote.ToString())))
        {
            // Never hand out a session secret we could not audit.
            lock (_gate)
            {
                if (_sessionId == generation)
                {
                    _secret = null;
                    _pairedSource = null;
                    _exemptions.Reset();
                }
            }
            StateChanged?.Invoke();
            return (500, Error(
                "The audit log could not be written; pairing was refused."));
        }
        StateChanged?.Invoke();
        return (200, Ok(new Dictionary<string, object?>
        {
            ["paired"] = true,
            ["secret"] = secret,
            ["expiresAt"] = expiresAt.ToString("o")
        }));
    }

    private (int, object) Authorized(Request req, IPAddress remote, Func<(int, object)> action)
    {
        var failure = CheckAuthorization(req, remote);
        return failure ?? action();
    }

    private async Task<(int, object)> AuthorizedAsync(
        Request req, IPAddress remote, Func<Task<(int, object)>> action)
    {
        var failure = CheckAuthorization(req, remote);
        if (failure is not null) return failure.Value;
        return await action();
    }

    /// <summary>Returns an error result, or null when the request is authorized.</summary>
    private (int, object)? CheckAuthorization(Request req, IPAddress remote)
    {
        string? presented = null;
        if (req.Headers.TryGetValue("Authorization", out var auth) &&
            auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            presented = auth[7..].Trim();
        }

        string? secret;
        IPAddress? pairedSource;
        lock (_gate)
        {
            if (!_active)
                return (403, Error("Control is off."));
            secret = _secret;
            pairedSource = _pairedSource;
        }
        if (secret is null || pairedSource is null)
        {
            WriteFailureAudit($"auth_rejected:{remote}:{req.Path}", "auth_rejected", ("path", req.Path),
                ("source", remote.ToString()), ("reason", "not_paired"));
            return (403, Error("Not paired. Pair first."));
        }
        if (!pairedSource.Equals(remote))
        {
            WriteFailureAudit($"auth_rejected:{remote}:{req.Path}", "auth_rejected", ("path", req.Path),
                ("source", remote.ToString()), ("reason", "different_source"));
            return (403, Error("This session is paired with a different source."));
        }
        if (presented is null || !FixedTimeSecretEquals(presented, secret))
        {
            WriteFailureAudit($"auth_rejected:{remote}:{req.Path}", "auth_rejected", ("path", req.Path),
                ("source", remote.ToString()), ("reason", "bad_secret"));
            return (401, Error("Invalid session secret."));
        }
        lock (_gate) _lastActivity = DateTimeOffset.Now;
        return null;
    }

    /// <summary>Privacy gate: rate limit first, then a successful
    /// audit write BEFORE any private data is returned. Returns an
    /// error result, or null when the read may proceed to return.</summary>
    private (int, object)? PrivacyGate(
        SlidingWindowLimiter limiter, string eventName,
        params (string Key, object? Value)[] fields)
    {
        if (!limiter.TryAcquire(DateTimeOffset.Now, out int retryAfter))
        {
            WriteFailureAudit($"rate_limited:{eventName}", "rate_limited",
                ("action", eventName), ("retryAfterSeconds", retryAfter));
            return (429, Error(
                $"Too many {eventName} requests. Try again in {retryAfter} seconds."));
        }
        if (!WriteAudit(eventName, fields))
            return (500, Error(
                "The audit log could not be written; the request was refused."));
        return null;
    }

    private static bool FixedTimeSecretEquals(string presented, string expected)
    {
        byte[] a = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        byte[] b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ---------- endpoints ----------

    private (int, object) Info()
    {
        var drives = new List<object>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                drives.Add(new Dictionary<string, object?>
                {
                    ["name"] = drive.Name,
                    ["totalBytes"] = drive.TotalSize,
                    ["freeBytes"] = drive.AvailableFreeSpace,
                    ["totalGB"] = Math.Round(drive.TotalSize / 1073741824.0, 1),
                    ["freeGB"] = Math.Round(drive.AvailableFreeSpace / 1073741824.0, 1)
                });
            }
            catch
            {
                // Skip unreadable drives.
            }
        }

        IPAddress? listen;
        DateTimeOffset expiresAt;
        lock (_gate) { listen = _listenAddress; expiresAt = _expiresAt; }

        if (PrivacyGate(_infoLimiter, "info") is { } infoGate) return infoGate;
        return (200, Ok(new Dictionary<string, object?>
        {
            ["computerName"] = Environment.MachineName,
            ["userName"] = Environment.UserName,
            ["os"] = Environment.OSVersion.VersionString,
            ["architecture"] = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
            ["port"] = Port,
            ["listenAddress"] = listen?.ToString(),
            ["expiresAt"] = expiresAt.ToString("o"),
            ["drives"] = drives
        }));
    }

    private (int, object) Log()
    {
        // Reading the audit log is itself audited before entries
        // are returned, and rate-limited like other private reads.
        if (PrivacyGate(_infoLimiter, "log_read") is { } gate) return gate;
        var entries = _audit.ReadRecent(100);
        return (200, Ok(new Dictionary<string, object?> { ["entries"] = entries }));
    }


    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(
        IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(
        System.Drawing.Point point, uint flags);

    /// <summary>Detect monitors fresh on every call (screen 1 =
    /// primary, screen 2 = next), so a monitor added or removed
    /// during the session is seen immediately, never cached.</summary>
    private IReadOnlyList<MonitorInfo> DetectMonitors()
    {
        var list = new List<MonitorInfo>();
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            int dpi = 96;
            try
            {
                IntPtr handle = MonitorFromPoint(
                    new System.Drawing.Point(
                        screen.Bounds.X + screen.Bounds.Width / 2,
                        screen.Bounds.Y + screen.Bounds.Height / 2), 2);
                if (handle != IntPtr.Zero &&
                    GetDpiForMonitor(handle, 0, out uint dpiX, out _) == 0 &&
                    dpiX > 0)
                    dpi = (int)dpiX;
            }
            catch { /* DPI is informational; bounds still exact */ }
            list.Add(new MonitorInfo(
                Index: 0,
                Bounds: new RectI(screen.Bounds.X, screen.Bounds.Y,
                    screen.Bounds.Width, screen.Bounds.Height),
                WorkArea: new RectI(screen.WorkingArea.X,
                    screen.WorkingArea.Y, screen.WorkingArea.Width,
                    screen.WorkingArea.Height),
                Primary: screen.Primary,
                Dpi: dpi));
        }
        var ordered = MonitorLogic.Order(list);
        string fingerprint = MonitorLogic.Fingerprint(ordered);
        string? previous;
        lock (_gate)
        {
            previous = _monitorFingerprint;
            _monitorFingerprint = fingerprint;
        }
        if (previous is not null && previous != fingerprint)
        {
            // Layout changed mid-session: element references and
            // cursor positions from the old layout are invalid.
            _semanticUi.Clear();
            lock (_gate) _captureMonitorFingerprint = null;
            try { CursorRequested?.Invoke(CursorAction.Hide, null, null); }
            catch { }
            WriteAudit("monitors_changed",
                ("count", ordered.Count), ("layout", fingerprint));
        }
        return ordered;
    }

    private static Dictionary<string, object?> MonitorJson(MonitorInfo m) =>
        new()
        {
            ["index"] = m.Index,
            ["primary"] = m.Primary,
            ["x"] = m.Bounds.X, ["y"] = m.Bounds.Y,
            ["width"] = m.Bounds.Width, ["height"] = m.Bounds.Height,
            ["workArea"] = new Dictionary<string, object?>
            {
                ["x"] = m.WorkArea.X, ["y"] = m.WorkArea.Y,
                ["width"] = m.WorkArea.Width,
                ["height"] = m.WorkArea.Height
            },
            ["dpi"] = m.Dpi,
            ["scalePercent"] = m.ScalePercent
        };

    private (int, object) Monitors()
    {
        if (PrivacyGate(_infoLimiter, "monitors") is { } gate) return gate;
        var monitors = DetectMonitors();
        return (200, Ok(new Dictionary<string, object?>
        {
            ["count"] = monitors.Count,
            ["monitors"] = monitors.Select(
                m => (object)MonitorJson(m)).ToList()
        }));
    }

    private (int, object) Screenshot()
    {
        var bounds = SystemInformation.VirtualScreen;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return (500, Error("No screen available."));
        using var bmp = new Bitmap(bounds.Width, bounds.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        if (PrivacyGate(_screenshotLimiter, "screenshot",
                ("width", bounds.Width), ("height", bounds.Height)) is { } gate)
            return gate;
        var monitors = DetectMonitors();
        return (200, Ok(new Dictionary<string, object?>
        {
            ["pngBase64"] = Convert.ToBase64String(ms.ToArray()),
            ["width"] = bounds.Width,
            ["height"] = bounds.Height,
            ["originX"] = bounds.X,
            ["originY"] = bounds.Y,
            ["monitors"] = monitors.Select(
                m => (object)MonitorJson(m)).ToList()
        }));
    }


    /// <summary>Stage-0 signal cursor: show/hide/move/ripple only.
    /// One policy gate (CursorPolicy) for every action; coordinates
    /// must land inside the virtual desktop. No click, no typing,
    /// no real-mouse movement exists on this path.</summary>
    private (int, object) Cursor(Request req, CursorAction action)
    {
        if (!_cursorLimiter.TryAcquire(DateTimeOffset.Now, out int retry))
            return (429, Error(
                $"Too many cursor requests. Try again in {retry} seconds."));
        int? x = null, y = null;
        if (req.Body.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(req.Body);
                var root = doc.RootElement;
                if (root.TryGetProperty("x", out var xv) &&
                    xv.ValueKind == JsonValueKind.Number)
                    x = xv.GetInt32();
                if (root.TryGetProperty("y", out var yv) &&
                    yv.ValueKind == JsonValueKind.Number)
                    y = yv.GetInt32();
            }
            catch
            {
                return (400, Error("Body must be JSON: {\"x\": 0, \"y\": 0}."));
            }
        }
        if (CursorPolicy.NeedsPoint(action) && (x is null || y is null))
            return (400, Error("Missing \"x\" / \"y\"."));
        if (x is not null && y is not null)
        {
            // Validate against the monitors detected right now:
            // dead zones between displays are refused, and a
            // removed monitor's area stops being valid instantly.
            var monitors = DetectMonitors();
            if (!MonitorLogic.IsPointOnAnyMonitor(
                    monitors, x.Value, y.Value))
                return (400, Error(
                    "Point is not on any detected monitor."));
        }
        bool handled = false;
        try { handled = CursorRequested?.Invoke(action, x, y) ?? false; }
        catch { handled = false; }
        if (!handled)
            return (500, Error("Cursor overlay is unavailable."));
        // Audit show/hide/ripple always; moves at most once a second
        // so a smooth path cannot flood the log.
        var now = DateTimeOffset.Now;
        if (action != CursorAction.Move ||
            now - _lastCursorAudit >= TimeSpan.FromSeconds(1))
        {
            _lastCursorAudit = now;
            if (!WriteAudit("cursor_" + action.ToString().ToLowerInvariant(),
                    ("x", x), ("y", y)))
                return (500, Error("Audit log unavailable."));
        }
        return (200, Ok(new Dictionary<string, object?>
        {
            ["action"] = action.ToString().ToLowerInvariant(),
            ["x"] = x, ["y"] = y
        }));
    }


    /// <summary>Stage-1 semantic capture: actionable UIA elements of
    /// the foreground window, ids bound to this capture. Privacy
    /// gate first (rate limit + audit before data returns); element
    /// values are never returned, password fields are flagged
    /// blocked, Mem's own window is refused outright.</summary>
    private (int, object) UiElements()
    {
        if (PrivacyGate(_uiCaptureLimiter, "ui_elements") is { } gate)
            return gate;
        var monitors = DetectMonitors();
        var capture = _semanticUi.Capture(out string error);
        if (capture is null)
            return (409, Error(error));
        lock (_gate)
            _captureMonitorFingerprint =
                MonitorLogic.Fingerprint(monitors);
        var elements = capture.Elements.Select(e =>
            (object)new Dictionary<string, object?>
            {
                ["id"] = e.Id,
                ["name"] = e.Name,
                ["automationId"] = e.AutomationId,
                ["controlType"] = e.ControlType,
                ["x"] = e.Bounds.X, ["y"] = e.Bounds.Y,
                ["width"] = e.Bounds.Width, ["height"] = e.Bounds.Height,
                ["enabled"] = e.Enabled,
                ["isPassword"] = e.IsPassword,
                ["patterns"] = e.Patterns,
                ["monitor"] = MonitorLogic.IndexForPoint(monitors,
                    e.Bounds.X + e.Bounds.Width / 2,
                    e.Bounds.Y + e.Bounds.Height / 2),
                ["policy"] = e.InvokeDecision.ToString().ToLowerInvariant()
            }).ToList();
        return (200, Ok(new Dictionary<string, object?>
        {
            ["captureId"] = capture.CaptureId,
            ["windowTitle"] = capture.WindowTitle,
            ["processName"] = capture.ProcessName,
            ["monitors"] = monitors.Select(
                m => (object)MonitorJson(m)).ToList(),
            ["elements"] = elements
        }));
    }

    /// <summary>Stage-1 semantic action (invoke / set-value / select).
    /// One policy gate (UiPolicy) for every path: password, consent,
    /// payment and 2FA controls are hard-blocked; destructive or
    /// committing labels need a local confirmation every time
    /// (ConfirmKind.Always, Enter never approves). The overlay
    /// cursor moves to the element with a ripple before the pattern
    /// runs, the audit entry (never the typed text) is written
    /// before execution, and identity is re-verified at run time.</summary>
    private async Task<(int, object)> UiActionAsync(
        Request req, UiAction action)
    {
        if (req.Oversized || req.Body.Length > MaxBodyBytes)
            return (413, Error("Request body too large."));
        if (!_uiActionLimiter.TryAcquire(DateTimeOffset.Now, out int retry))
            return (429, Error(
                $"Too many UI actions. Try again in {retry} seconds."));
        string? elementId;
        string? text = null;
        try
        {
            using var doc = JsonDocument.Parse(req.Body);
            var root = doc.RootElement;
            elementId = root.TryGetProperty("elementId", out var id)
                ? id.GetString() : null;
            if (action == UiAction.SetValue)
                text = root.TryGetProperty("text", out var t)
                    ? t.GetString() : null;
        }
        catch
        {
            return (400, Error(
                "Body must be JSON: {\"elementId\": \"c1-e0\"} " +
                "(plus \"text\" for set-value)."));
        }
        if (action == UiAction.SetValue && text is null)
            return (400, Error("Missing \"text\"."));
        if (text is { Length: > 10_000 })
            return (413, Error("Text too long (max 10000 characters)."));

        var monitorsNow = DetectMonitors();
        string? captureFingerprint;
        lock (_gate) captureFingerprint = _captureMonitorFingerprint;
        if (captureFingerprint is not null &&
            captureFingerprint != MonitorLogic.Fingerprint(monitorsNow))
            return (409, Error(
                "Monitor layout changed since capture. Capture again."));
        var info = _semanticUi.Resolve(elementId, out string resolveError);
        if (info is null)
            return (409, Error(resolveError));
        if (!info.Enabled)
            return (409, Error("Element is disabled."));

        var decision = UiPolicy.Classify(info.Name, info.AutomationId,
            null, info.IsPassword, isOwnProcess: false, action);
        string actionName = action switch
        {
            UiAction.Invoke => "invoke",
            UiAction.SetValue => "set_value",
            _ => "select"
        };
        if (decision == UiDecision.Block)
        {
            WriteFailureAudit($"ui_blocked:{actionName}", "ui_blocked",
                ("action", actionName), ("element", info.Name));
            return (403, Error(
                "Blocked by policy: password, consent, payment and " +
                "2FA controls are never driven semantically."));
        }
        if (decision == UiDecision.Confirm)
        {
            var denied = await ConfirmAsync(
                "Confirm UI action",
                $"The assistant wants to {actionName.Replace('_', ' ')} " +
                $"\"{info.Name}\" ({info.ControlType}). " +
                "This looks destructive or committing.",
                $"Element {info.Id} at {info.Bounds.X},{info.Bounds.Y}",
                ConfirmKind.Always);
            if (denied is not null) return denied.Value;
        }
        if (SessionEndedError() is { } ended) return ended;

        // Audit before execution, fail closed; typed text is never
        // logged, only its length.
        if (!WriteAudit("ui_" + actionName,
                ("element", info.Name),
                ("controlType", info.ControlType),
                ("elementId", info.Id),
                ("textLength", text?.Length)))
            return (500, Error(
                "The audit log could not be written; the action " +
                "was refused."));

        // Ripple-only intent at the element center (cursor hidden
        // by default since 4.0.17), a beat for fadhel to see it,
        // then the pattern runs. His real mouse never moves.
        int cx = info.Bounds.X + info.Bounds.Width / 2;
        int cy = info.Bounds.Y + info.Bounds.Height / 2;
        try
        {
            CursorRequested?.Invoke(CursorAction.Ripple, cx, cy);
        }
        catch { /* overlay is presentation; policy already passed */ }
        await Task.Delay(300);
        if (SessionEndedError() is { } endedLate) return endedLate;

        bool ok = false;
        string execError = "";
        var run = Task.Run(() =>
            _semanticUi.Execute(info.Id, action, text, out execError));
        if (await Task.WhenAny(run, Task.Delay(10_000)) == run)
            ok = run.Result;
        else
            return (504, Error(
                "UI action timed out; it may still complete in the " +
                "target app. Re-capture before retrying."));
        if (!ok)
            return (409, Error(execError));
        return (200, Ok(new Dictionary<string, object?>
        {
            ["action"] = actionName,
            ["elementId"] = info.Id,
            ["element"] = info.Name,
            ["monitor"] = MonitorLogic.IndexForPoint(monitorsNow,
                info.Bounds.X + info.Bounds.Width / 2,
                info.Bounds.Y + info.Bounds.Height / 2)
        }));
    }

    /// <summary>Stage-2 synthetic pen (click / type / key). Click
    /// is a PT_PEN tap that never moves the owner's mouse; type/key
    /// are injected keyboard input into the foreground window.
    /// One policy gate (PenPolicy): Mem's own window, consent /
    /// credential processes, and consent/payment/2FA-titled windows
    /// are hard-blocked; keys are an allowlist. Click coordinates
    /// must be on a detected monitor and occlusion-clear (the root
    /// window at the point IS the foreground root), the overlay
    /// cursor shows intent with a ripple first, the owner's recent
    /// input makes us yield, identity is re-verified after the
    /// visual beat, and the audit entry (text length only, never
    /// the text) is written before injection, fail-closed.</summary>
    private async Task<(int, object)> PenActionAsync(
        Request req, PenAction action)
    {
        if (req.Oversized || req.Body.Length > MaxBodyBytes)
            return (413, Error("Request body too large."));
        if (!_penLimiter.TryAcquire(DateTimeOffset.Now, out int retry))
            return (429, Error(
                $"Too many pen actions. Try again in {retry} seconds."));
        int? x = null, y = null;
        string? text = null, keyName = null;
        try
        {
            using var doc = JsonDocument.Parse(req.Body);
            var root = doc.RootElement;
            if (root.TryGetProperty("x", out var xv) &&
                xv.ValueKind == JsonValueKind.Number)
                x = xv.GetInt32();
            if (root.TryGetProperty("y", out var yv) &&
                yv.ValueKind == JsonValueKind.Number)
                y = yv.GetInt32();
            text = root.TryGetProperty("text", out var t)
                ? t.GetString() : null;
            keyName = root.TryGetProperty("key", out var k)
                ? k.GetString() : null;
        }
        catch
        {
            return (400, Error(
                "Body must be JSON: {\"x\":0,\"y\":0} for click, " +
                "{\"text\":\"...\"} for type, {\"key\":\"enter\"} " +
                "for key."));
        }
        string actionName = action.ToString().ToLowerInvariant();
        ushort virtualKey = 0;
        bool needsCtrl = false, needsShift = false;
        switch (action)
        {
            case PenAction.Click when x is null || y is null:
                return (400, Error("Missing \"x\" / \"y\"."));
            case PenAction.Type when !PenPolicy.IsTypeTextAllowed(text):
                return (400, Error(
                    $"Text must be 1-{PenPolicy.MaxTypeChars} " +
                    "characters without control characters."));
            case PenAction.Key when !PenPolicy.TryParseKey(
                    keyName, out virtualKey, out needsCtrl,
                    out needsShift):
                return (400, Error(
                    "Key is not allowlisted. Allowed: enter, " +
                    "escape, tab, backspace, delete, space, arrows, " +
                    "home, end, pageup, pagedown, ctrl+a/c/v/x/z/y/s/f/" +
                    "b/i/u/d/l/k, ctrl+home/end/left/right/backspace/" +
                    "delete, shift+tab/arrows/home/end, " +
                    "ctrl+shift+z/left/right/home/end."));
        }

        var monitors = DetectMonitors();
        int? monitor = null;
        if (action == PenAction.Click)
        {
            monitor = MonitorLogic.IndexForPoint(
                monitors, x!.Value, y!.Value);
            if (monitor is null)
                return (400, Error(
                    "Point is not on any detected monitor."));
        }

        var foreground = PenInput.Foreground();
        if (foreground is null)
            return (409, Error("No foreground window."));
        if (PenPolicy.ClassifyWindow(foreground.Title,
                foreground.ProcessName, foreground.IsOwnProcess)
            == UiDecision.Block)
        {
            WriteFailureAudit($"pen_blocked:{actionName}", "pen_blocked",
                ("action", actionName),
                ("process", foreground.ProcessName));
            return (403, Error(
                "Blocked by policy: Mem's own window and consent, " +
                "credential, payment and 2FA windows are never " +
                "driven by the pen."));
        }
        if (action == PenAction.Click &&
            !PenPolicy.IsOcclusionClear(
                foreground.Root.ToInt64(),
                PenInput.RootAtPoint(x!.Value, y!.Value).ToInt64()))
            return (409, Error(
                "Point is occluded or belongs to a background " +
                "window. Bring the target window forward first."));
        if (PenPolicy.ShouldYield(PenInput.NowTick(),
                PenInput.LastInputTick(), _lastOwnInputTick))
            return (409, Error(
                "Owner input detected just now; yielding. " +
                "Re-check the screen before retrying."));

        if (!WriteAudit("pen_" + actionName,
                ("x", x), ("y", y), ("monitor", monitor),
                ("process", foreground.ProcessName),
                ("textLength", text?.Length),
                ("key", action == PenAction.Key ? keyName : null)))
            return (500, Error(
                "The audit log could not be written; the action " +
                "was refused."));

        // Ripple-only intent before acting (cursor hidden by
        // default since 4.0.17): click ripples at the point;
        // type/key have no point, so it ripples where it is.
        try
        {
            if (action == PenAction.Click)
                CursorRequested?.Invoke(
                    CursorAction.Ripple, x, y);
            else
                CursorRequested?.Invoke(
                    CursorAction.Ripple, null, null);
        }
        catch { /* overlay is presentation; policy already passed */ }
        await Task.Delay(300);
        if (SessionEndedError() is { } ended) return ended;

        // Re-verify at execution time: same foreground window,
        // still occlusion-clear, owner still not fighting us.
        var foregroundNow = PenInput.Foreground();
        if (foregroundNow is null ||
            foregroundNow.Root != foreground.Root)
            return (409, Error(
                "Foreground window changed; action aborted. " +
                "Re-check the screen before retrying."));
        if (action == PenAction.Click &&
            !PenPolicy.IsOcclusionClear(
                foregroundNow.Root.ToInt64(),
                PenInput.RootAtPoint(x!.Value, y!.Value).ToInt64()))
            return (409, Error(
                "Point became occluded; click aborted."));
        if (PenPolicy.ShouldYield(PenInput.NowTick(),
                PenInput.LastInputTick(), _lastOwnInputTick))
            return (409, Error(
                "Owner input detected; yielding. " +
                "Re-check the screen before retrying."));

        string execError = "";
        var run = Task.Run(() =>
        {
            string tapError;
            bool result = action switch
            {
                PenAction.Click => PenInput.Tap(
                    x!.Value, y!.Value, out tapError),
                PenAction.Type => PenInput.TypeText(
                    text!, out tapError),
                _ => PenInput.PressKey(
                    virtualKey, needsCtrl, needsShift, out tapError)
            };
            execError = tapError;
            return result;
        });
        bool ok;
        if (await Task.WhenAny(run, Task.Delay(10_000)) == run)
            ok = run.Result;
        else
            return (504, Error(
                "Pen action timed out; it may still complete. " +
                "Re-check the screen before retrying."));
        _lastOwnInputTick = PenInput.NowTick();
        if (!ok)
            return (409, Error(execError));
        return (200, Ok(new Dictionary<string, object?>
        {
            ["action"] = actionName,
            ["x"] = x, ["y"] = y,
            ["monitor"] = monitor,
            ["process"] = foreground.ProcessName,
            ["textLength"] = text?.Length,
            ["key"] = action == PenAction.Key ? keyName : null
        }));
    }

    // ---------- stage 3: explicit foreground SendInput ----------
    //
    // Separation first: stage 1 (semantic UIA) and stage 2
    // (synthetic pen) never move the owner's mouse or steal focus
    // and stay the preferred paths. Stage 3 is the explicit last
    // resort for surfaces that ignore both. Honest limitation:
    // Windows has one system cursor, so SendInput necessarily
    // shares it — there is no separate physical cursor to drive.
    // Mitigations: a separate local enable per session (never
    // stored, dies with the session), ripple-only intent (the
    // overlay arrow stays hidden), click/drag/scroll restore the
    // owner's cursor position, owner input yields/aborts, and the
    // stage-2 hard blocks (Mem's own window, consent, credential,
    // password, payment, 2FA) apply unchanged. A foreground click
    // can focus the clicked window — that is inherent to a real
    // click and is stated in the enable dialog.

    private bool ForegroundEnabledNow()
    {
        lock (_gate)
            return _active &&
                ForegroundPolicy.IsEnabled(
                    _foregroundEnabledSession, _sessionId);
    }

    private async Task<(int, object)> ForegroundEnableAsync()
    {
        if (ForegroundEnabledNow())
            return (200, Ok(new Dictionary<string, object?>
            {
                ["enabled"] = true, ["alreadyEnabled"] = true
            }));
        var denied = await ConfirmAsync(
            "Enable foreground mouse/keyboard?",
            "The assistant wants to enable stage-3 foreground " +
            "input for this control session only.\n\n" +
            "Unlike the semantic and synthetic-pen paths (which " +
            "never move your mouse), this drives the real system " +
            "cursor with SendInput: Windows has one cursor, so it " +
            "is shared, and a click can focus the clicked window. " +
            "Click, drag and scroll put your cursor back where it " +
            "was; move leaves it at the target. Your own input " +
            "makes it yield.\n\n" +
            "Mem's own window and consent, credential, password, " +
            "payment and 2FA windows stay hard-blocked. This " +
            "enable is never stored and ends with the session.",
            "POST /cursor/foreground/* (move, click, drag, " +
            "scroll, type, key)",
            ConfirmKind.Always);
        if (denied is not null) return denied.Value;
        int sessionId;
        lock (_gate) sessionId = _sessionId;
        if (!WriteAudit("foreground_enabled",
                ("sessionId", sessionId)))
            return (500, Error(
                "The audit log could not be written; foreground " +
                "mode was not enabled."));
        lock (_gate)
        {
            if (!_active || _sessionId != sessionId)
                return (403, Error("Control session ended."));
            _foregroundEnabledSession = sessionId;
        }
        return (200, Ok(new Dictionary<string, object?>
        {
            ["enabled"] = true, ["alreadyEnabled"] = false
        }));
    }

    private (int, object) ForegroundDisable()
    {
        bool wasEnabled = ForegroundEnabledNow();
        lock (_gate) _foregroundEnabledSession = 0;
        if (!WriteAudit("foreground_disabled",
                ("wasEnabled", wasEnabled)))
            return (500, Error("Audit log unavailable."));
        return (200, Ok(new Dictionary<string, object?>
        {
            ["enabled"] = false, ["wasEnabled"] = wasEnabled
        }));
    }

    private (int, object) ForegroundStatus() =>
        (200, Ok(new Dictionary<string, object?>
        {
            ["enabled"] = ForegroundEnabledNow()
        }));

    private async Task<(int, object)> ForegroundActionAsync(
        Request req, ForegroundAction action)
    {
        if (req.Oversized || req.Body.Length > MaxBodyBytes)
            return (413, Error("Request body too large."));
        if (!_foregroundLimiter.TryAcquire(
                DateTimeOffset.Now, out int retry))
            return (429, Error(
                $"Too many foreground actions. Try again in {retry} seconds."));
        if (!ForegroundEnabledNow())
            return (403, Error(
                "Foreground mode is not enabled for this session. " +
                "Enable it explicitly first " +
                "(POST /cursor/foreground/enable); it needs local " +
                "approval and is never stored."));
        int? x = null, y = null, toX = null, toY = null, delta = null;
        int? deltaX = null, clickCount = null;
        string? text = null, keyName = null, buttonName = null;
        bool doubleClick = false;
        var dragPath = new List<(int X, int Y)>();
        try
        {
            using var doc = JsonDocument.Parse(req.Body);
            var root = doc.RootElement;
            int? ReadInt(string name) =>
                root.TryGetProperty(name, out var v) &&
                v.ValueKind == JsonValueKind.Number &&
                v.TryGetInt32(out int n) ? n : null;
            x = ReadInt("x"); y = ReadInt("y");
            toX = ReadInt("toX"); toY = ReadInt("toY");
            delta = ReadInt("delta");
            deltaX = ReadInt("deltaX");
            clickCount = ReadInt("count");
            if (root.TryGetProperty("path", out var pathEl) &&
                pathEl.ValueKind == JsonValueKind.Array)
                foreach (var pt in pathEl.EnumerateArray())
                    if (pt.TryGetProperty("x", out var px) &&
                        px.TryGetInt32(out int pvx) &&
                        pt.TryGetProperty("y", out var py) &&
                        py.TryGetInt32(out int pvy))
                        dragPath.Add((pvx, pvy));
            text = root.TryGetProperty("text", out var t)
                ? t.GetString() : null;
            keyName = root.TryGetProperty("key", out var k)
                ? k.GetString() : null;
            buttonName = root.TryGetProperty("button", out var b)
                ? b.GetString() : null;
            doubleClick = root.TryGetProperty("double", out var d) &&
                d.ValueKind == JsonValueKind.True;
        }
        catch
        {
            return (400, Error(
                "Body must be JSON: {\"x\":0,\"y\":0} for move/click/" +
                "scroll (plus \"button\":\"right\", \"double\":true, " +
                "\"delta\":120,\"deltaX\":120,\"count\":2), " +
                "{\"x\":0,\"y\":0,\"toX\":0,\"toY\":0} or " +
                "{\"path\":[{\"x\":0,\"y\":0},{\"x\":9,\"y\":9}]} " +
                "for drag, {\"text\":\"...\"} for type, " +
                "{\"key\":\"enter\"} for key."));
        }
        string actionName = action.ToString().ToLowerInvariant();
        ushort virtualKey = 0;
        bool needsCtrl = false, needsShift = false,
            rightButton = false;
        int clicks = clickCount ?? (doubleClick ? 2 : 1);
        // Precise drag: path supplies start/end when x/toX absent.
        if (action == ForegroundAction.Drag && dragPath.Count >= 2)
        {
            x ??= dragPath[0].X; y ??= dragPath[0].Y;
            toX ??= dragPath[^1].X; toY ??= dragPath[^1].Y;
        }
        var expandedPath = dragPath.Count >= 2
            ? ForegroundPolicy.ExpandDragPath(dragPath)
            : new List<(int X, int Y)>();
        switch (action)
        {
            case ForegroundAction.Move or ForegroundAction.Click
                    or ForegroundAction.Scroll
                when x is null || y is null:
                return (400, Error("Missing \"x\" / \"y\"."));
            case ForegroundAction.Drag
                when x is null || y is null ||
                     toX is null || toY is null:
                return (400, Error(
                    "Missing \"x\" / \"y\" / \"toX\" / \"toY\"."));
            case ForegroundAction.Click
                when !ForegroundPolicy.TryParseButton(
                    buttonName, out rightButton):
                return (400, Error(
                    "Button must be \"left\" or \"right\"."));
            case ForegroundAction.Click
                when !ForegroundPolicy.IsClickCountAllowed(clicks):
                return (400, Error(
                    $"Click count must be 1-" +
                    $"{ForegroundPolicy.MaxClickCount}."));
            case ForegroundAction.Drag
                when dragPath.Count > 0 && expandedPath.Count == 0:
                return (400, Error(
                    $"Drag path must be 2-" +
                    $"{ForegroundPolicy.MaxDragWaypoints + 2} points " +
                    "within the path length bound."));
            case ForegroundAction.Scroll
                when !ForegroundPolicy.IsScrollAllowed(
                         delta ?? 0, deltaX ?? 0):
                return (400, Error(
                    $"Scroll delta/deltaX: at least one non-zero, " +
                    $"each within ±{ForegroundPolicy.MaxScrollDelta}."));
            case ForegroundAction.Type
                when !PenPolicy.IsTypeTextAllowed(text):
                return (400, Error(
                    $"Text must be 1-{PenPolicy.MaxTypeChars} " +
                    "characters without control characters."));
            case ForegroundAction.Key
                when !PenPolicy.TryParseKey(
                    keyName, out virtualKey, out needsCtrl,
                    out needsShift):
                return (400, Error(
                    "Key is not allowlisted. Allowed: enter, " +
                    "escape, tab, backspace, delete, space, arrows, " +
                    "home, end, pageup, pagedown, ctrl+a/c/v/x/z/y/s/f/" +
                    "b/i/u/d/l/k, ctrl+home/end/left/right/backspace/" +
                    "delete, shift+tab/arrows/home/end, " +
                    "ctrl+shift+z/left/right/home/end."));
        }

        var monitors = DetectMonitors();
        int? monitor = null;
        if (ForegroundPolicy.NeedsPoint(action))
        {
            monitor = MonitorLogic.IndexForPoint(
                monitors, x!.Value, y!.Value);
            if (monitor is null)
                return (400, Error(
                    "Point is not on any detected monitor."));
            if (ForegroundPolicy.NeedsEndPoint(action) &&
                MonitorLogic.IndexForPoint(
                    monitors, toX!.Value, toY!.Value) is null)
                return (400, Error(
                    "Drag end point is not on any detected monitor."));
            if (dragPath.Any(pt => MonitorLogic.IndexForPoint(
                    monitors, pt.X, pt.Y) is null))
                return (400, Error(
                    "A drag waypoint is not on any detected monitor."));
        }

        // Serialize foreground actions: two drags/clicks must never
        // interleave on the one shared system cursor.
        if (!await _foregroundGate.WaitAsync(0))
            return (409, Error(
                "Another foreground action is still running."));
        try
        {
            var foreground = PenInput.Foreground();
            if (foreground is null)
                return (409, Error("No foreground window."));
            if (ForegroundPolicy.ClassifyWindow(foreground.Title,
                    foreground.ProcessName, foreground.IsOwnProcess)
                == UiDecision.Block)
            {
                WriteFailureAudit(
                    $"foreground_blocked:{actionName}",
                    "foreground_blocked",
                    ("action", actionName),
                    ("process", foreground.ProcessName));
                return (403, Error(
                    "Blocked by policy: Mem's own window and " +
                    "consent, credential, password, payment and " +
                    "2FA windows are never driven in the " +
                    "foreground."));
            }
            if (ForegroundPolicy.NeedsOcclusion(action) &&
                !PenPolicy.IsOcclusionClear(
                    foreground.Root.ToInt64(),
                    PenInput.RootAtPoint(x!.Value, y!.Value)
                        .ToInt64()))
                return (409, Error(
                    "Point is occluded or belongs to a background " +
                    "window. Bring the target window forward first."));
            if (PenPolicy.ShouldYield(PenInput.NowTick(),
                    PenInput.LastInputTick(), _lastOwnInputTick))
                return (409, Error(
                    "Owner input detected just now; yielding. " +
                    "Re-check the screen before retrying."));

            if (!WriteAudit("foreground_" + actionName,
                    ("x", x), ("y", y), ("toX", toX), ("toY", toY),
                    ("monitor", monitor),
                    ("process", foreground.ProcessName),
                    ("button", action == ForegroundAction.Click
                        ? (rightButton ? "right" : "left") : null),
                    ("double", action == ForegroundAction.Click
                        ? doubleClick : null),
                    ("count", action == ForegroundAction.Click
                        ? clicks : null),
                    ("waypoints", dragPath.Count > 0
                        ? dragPath.Count : null),
                    ("delta", delta), ("deltaX", deltaX),
                    ("textLength", text?.Length),
                    ("key", action == ForegroundAction.Key
                        ? keyName : null)))
                return (500, Error(
                    "The audit log could not be written; the " +
                    "action was refused."));

            // Ripple-only intent (overlay arrow stays hidden);
            // type/key have no point, so it ripples where it is.
            try
            {
                if (ForegroundPolicy.NeedsPoint(action))
                    CursorRequested?.Invoke(
                        CursorAction.Ripple, x, y);
                else
                    CursorRequested?.Invoke(
                        CursorAction.Ripple, null, null);
            }
            catch { /* presentation; policy already passed */ }
            await Task.Delay(300);
            if (SessionEndedError() is { } ended) return ended;
            if (!ForegroundEnabledNow())
                return (403, Error(
                    "Foreground mode was disabled; action aborted."));

            var foregroundNow = PenInput.Foreground();
            if (foregroundNow is null ||
                foregroundNow.Root != foreground.Root)
                return (409, Error(
                    "Foreground window changed; action aborted. " +
                    "Re-check the screen before retrying."));
            if (ForegroundPolicy.NeedsOcclusion(action) &&
                !PenPolicy.IsOcclusionClear(
                    foregroundNow.Root.ToInt64(),
                    PenInput.RootAtPoint(x!.Value, y!.Value)
                        .ToInt64()))
                return (409, Error(
                    "Point became occluded; action aborted."));
            if (PenPolicy.ShouldYield(PenInput.NowTick(),
                    PenInput.LastInputTick(), _lastOwnInputTick))
                return (409, Error(
                    "Owner input detected; yielding. " +
                    "Re-check the screen before retrying."));

            string execError = "";
            bool restored = false;
            var run = Task.Run(() =>
            {
                bool haveOriginal = ForegroundInput.TryGetCursor(
                    out int originalX, out int originalY);
                string inputError;
                bool result = action switch
                {
                    ForegroundAction.Move => ForegroundInput.MoveTo(
                        x!.Value, y!.Value, out inputError),
                    ForegroundAction.Click => ForegroundInput.Click(
                        x!.Value, y!.Value, rightButton,
                        clicks, out inputError),
                    ForegroundAction.Drag when expandedPath.Count > 0 =>
                        ForegroundInput.DragPath(
                            expandedPath,
                            () => SessionEndedError() is not null ||
                                  !ForegroundEnabledNow(),
                            out inputError),
                    ForegroundAction.Drag => ForegroundInput.Drag(
                        x!.Value, y!.Value, toX!.Value, toY!.Value,
                        () => SessionEndedError() is not null ||
                              !ForegroundEnabledNow(),
                        out inputError),
                    ForegroundAction.Scroll =>
                        ForegroundInput.Scroll(
                            x!.Value, y!.Value, delta ?? 0,
                            deltaX ?? 0, out inputError),
                    ForegroundAction.Type => PenInput.TypeText(
                        text!, out inputError),
                    _ => PenInput.PressKey(
                        virtualKey, needsCtrl, needsShift,
                        out inputError)
                };
                execError = inputError;
                // Put the owner's cursor back — unless he grabbed
                // it meanwhile (position no longer where we left
                // it), in which case his position wins.
                if (haveOriginal &&
                    ForegroundPolicy.RestoresCursor(action))
                {
                    int leftX = action == ForegroundAction.Drag
                        ? toX!.Value : x!.Value;
                    int leftY = action == ForegroundAction.Drag
                        ? toY!.Value : y!.Value;
                    if (ForegroundInput.TryGetCursor(
                            out int curX, out int curY) &&
                        ForegroundPolicy.ShouldRestoreAt(
                            curX, curY, leftX, leftY))
                        restored = ForegroundInput.MoveTo(
                            originalX, originalY, out _);
                }
                return result;
            });
            bool ok;
            if (await Task.WhenAny(run, Task.Delay(15_000)) == run)
                ok = run.Result;
            else
                return (504, Error(
                    "Foreground action timed out; it may still " +
                    "complete. Re-check the screen before retrying."));
            _lastOwnInputTick = PenInput.NowTick();
            if (!ok)
                return (409, Error(execError));
            return (200, Ok(new Dictionary<string, object?>
            {
                ["action"] = actionName,
                ["x"] = x, ["y"] = y,
                ["toX"] = toX, ["toY"] = toY,
                ["monitor"] = monitor,
                ["process"] = foreground.ProcessName,
                ["cursorRestored"] = restored,
                ["textLength"] = text?.Length,
                ["key"] = action == ForegroundAction.Key
                    ? keyName : null
            }));
        }
        finally
        {
            _foregroundGate.Release();
        }
    }

    private async Task<(int, object)> ExecPowerShellAsync(Request req)
    {
        if (req.Oversized || req.Body.Length > MaxBodyBytes)
            return (413, Error("Request body too large."));
        string? script;
        int timeoutMs;
        try
        {
            using var doc = JsonDocument.Parse(req.Body);
            var root = doc.RootElement;
            script = root.TryGetProperty("script", out var s) ? s.GetString() : null;
            timeoutMs = ReadTimeout(root);
        }
        catch
        {
            return (400, Error("Body must be JSON: {\"script\": \"...\", \"timeoutMs\": 120000}."));
        }
        if (string.IsNullOrWhiteSpace(script))
            return (400, Error("Missing \"script\"."));

        var denied = await ConfirmExecutionAsync(
            "Allow PowerShell command?",
            "The paired assistant wants to run this PowerShell script on this PC:",
            script);
        if (denied is not null)
        {
            _audit.Write("exec_denied", ("kind", "powershell"));
            return denied.Value;
        }

        string scriptHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(script)))[..12].ToLowerInvariant();
        var stopwatch = Stopwatch.StartNew();

        // Absolute, trusted PowerShell path — never resolved through
        // PATH or the current directory, where a planted
        // powershell.exe could win the search order.
        string powerShell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powerShell))
            return (500, Error("Windows PowerShell was not found in System32."));

        // Run from a script file inside Mem's own data folder (user
        // profile ACLs, not shared temp). The file is written and
        // closed BEFORE PowerShell starts: holding it open with
        // DeleteOnClose broke execution live on 24 Dec 2026 because
        // PowerShell's reader does not share delete access.
        string scriptDir = Path.Combine(AppSettings.DataDir, "scripts");
        string? tempFile = null;
        try
        {
            tempFile = TempScriptFile.Write(scriptDir, script);
            var psi = new ProcessStartInfo
            {
                FileName = powerShell,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(tempFile);

            ExecResult result;
            try
            {
                result = await RunProcessAsync(psi, timeoutMs);
            }
            catch (InvalidOperationException)
            {
                _audit.Write("exec_denied", ("kind", "powershell"),
                    ("reason", "session_ended"));
                return (403, Error("Control session ended."));
            }
            _audit.Write("exec_powershell",
                ("exitCode", result.ExitCode),
                ("durationMs", stopwatch.ElapsedMilliseconds),
                ("scriptLength", script.Length),
                ("scriptSha256", scriptHash),
                ("timedOut", result.TimedOut));
            return (200, Ok(ExecPayload(result)));
        }
        finally
        {
            TempScriptFile.DeleteQuietly(tempFile);
        }
    }

    private async Task<(int, object)> ExecRunAsync(Request req)
    {
        if (req.Oversized || req.Body.Length > MaxBodyBytes)
            return (413, Error("Request body too large."));
        string? program;
        var args = new List<string>();
        string? argumentsText = null;
        int timeoutMs;
        try
        {
            using var doc = JsonDocument.Parse(req.Body);
            var root = doc.RootElement;
            program =
                (root.TryGetProperty("program", out var p) ? p.GetString() : null) ??
                (root.TryGetProperty("fileName", out var f) ? f.GetString() : null) ??
                (root.TryGetProperty("command", out var c) ? c.GetString() : null);
            if (root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in a.EnumerateArray())
                    args.Add(item.GetString() ?? "");
            }
            if (root.TryGetProperty("arguments", out var at) &&
                at.ValueKind == JsonValueKind.String)
            {
                argumentsText = at.GetString();
            }
            timeoutMs = ReadTimeout(root);
        }
        catch
        {
            return (400, Error("Body must be JSON: {\"program\": \"...\", \"args\": [\"...\"]}."));
        }
        if (string.IsNullOrWhiteSpace(program))
            return (400, Error("Missing \"program\"."));
        string ext = Path.GetExtension(program).ToLowerInvariant();
        if (ext is ".bat" or ".cmd" or ".ps1")
            return (400, Error("Batch and script files are not run directly; use /exec/powershell."));

        string display = argumentsText is not null
            ? $"{program} {argumentsText}"
            : string.Join(" ", new[] { program }.Concat(args.Select(QuoteForDisplay)));
        var denied = await ConfirmExecutionAsync(
            "Allow program?",
            "The paired assistant wants to run this program on this PC:",
            display);
        if (denied is not null)
        {
            _audit.Write("exec_denied", ("kind", "run"),
                ("program", Path.GetFileName(program)));
            return denied.Value;
        }

        var psi = new ProcessStartInfo
        {
            FileName = program,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (argumentsText is not null)
            psi.Arguments = argumentsText;
        else
            foreach (string arg in args) psi.ArgumentList.Add(arg);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var result = await RunProcessAsync(psi, timeoutMs);
            _audit.Write("exec_run",
                ("program", Path.GetFileName(program)),
                ("exitCode", result.ExitCode),
                ("durationMs", stopwatch.ElapsedMilliseconds),
                ("timedOut", result.TimedOut));
            return (200, Ok(ExecPayload(result)));
        }
        catch (InvalidOperationException)
        {
            _audit.Write("exec_denied", ("kind", "run"),
                ("reason", "session_ended"));
            return (403, Error("Control session ended."));
        }
        catch (Exception ex)
        {
            _audit.Write("exec_run_failed",
                ("program", Path.GetFileName(program)),
                ("error", ex.GetType().Name));
            return (400, Error($"Could not start program: {ex.Message}"));
        }
    }

    private static string QuoteForDisplay(string arg) =>
        arg.Contains(' ') || arg.Contains('"')
            ? "\"" + arg.Replace("\"", "\\\"") + "\""
            : arg;

    private static int ReadTimeout(JsonElement root)
    {
        int timeout = 120_000;
        if (root.TryGetProperty("timeoutMs", out var t) &&
            t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int value))
        {
            timeout = value;
        }
        return Math.Clamp(timeout, 1_000, MaxTimeoutMs);
    }

    /// <summary>
    /// Local confirmation. Returns an error result when denied, or null
    /// when allowed. Exemptions are split by kind (see ConfirmKind):
    /// execution approval never comes from open/launch/write, and
    /// destructive actions always ask, every time.
    /// </summary>
    private Task<(int, object)?> ConfirmExecutionAsync(
        string title, string message, string detail) =>
        ConfirmAsync(title, message, detail, ConfirmKind.Execution);

    private async Task<(int, object)?> ConfirmAsync(
        string title, string message, string detail, ConfirmKind kind)
    {
        // Honest scope, in the dialog itself: an execution approval
        // with reduced confirmations means broad control for the rest
        // of the session; an open/launch/write approval never does.
        if (kind == ConfirmKind.Execution && ReduceConfirmations())
            message += "\n\nApproving also grants the execution " +
                       "exemption: further commands this session run " +
                       "without asking — broad control until the " +
                       "session ends or you stop it.";
        if (IsAdministrator())
            message += "\n\nWarning: Mem is running as administrator, " +
                       "so this would run with administrator rights.";

        int generation;
        lock (_gate)
        {
            if (!_active || DateTimeOffset.Now >= _expiresAt)
                return (403, Error("Control is off."));
            generation = _sessionId;
            if (_exemptions.IsExempt(kind, ReduceConfirmations()))
            {
                // Even exempt actions are audited before they run; if
                // the log cannot be written the action is refused.
                return WriteAudit("confirmation_exempt",
                        ("kind", kind.ToString()), ("title", title))
                    ? null
                    : (500, Error("The audit log could not be written; " +
                                  "the action was refused."));
            }
        }

        bool approved = false;
        try
        {
            await _promptGate.WaitAsync();
            try
            {
                // Re-check inside the prompt gate: a concurrent approval
                // of the SAME kind may already cover this session. A
                // different kind never does (split exemptions).
                lock (_gate)
                {
                    if (!_active || _sessionId != generation ||
                        DateTimeOffset.Now >= _expiresAt)
                        return (403, Error("Control session ended."));
                    if (_exemptions.IsExempt(kind, ReduceConfirmations()))
                        return WriteAudit("confirmation_exempt",
                                ("kind", kind.ToString()), ("title", title))
                            ? null
                            : (500, Error("The audit log could not be " +
                                          "written; the action was refused."));
                }
                if (ConfirmRequested is not null)
                    approved = await ConfirmRequested(title, message, detail);
            }
            finally
            {
                _promptGate.Release();
            }
        }
        catch
        {
            approved = false;
        }

        lock (_gate)
        {
            // An approval that lands after expiry (or after Stop) must
            // not authorize the action.
            if (!_active || _sessionId != generation ||
                DateTimeOffset.Now >= _expiresAt)
                return (403, Error("Control session ended before confirmation completed."));
            if (approved)
                _exemptions.Grant(kind, ReduceConfirmations());
        }
        if (!approved)
            return (403, Error("The request was denied locally."));
        // Audit gate: a confirmed dangerous action never runs unaudited.
        if (!WriteAudit("confirmation_approved",
                ("kind", kind.ToString()), ("title", title)))
            return (500, Error("The audit log could not be written; " +
                               "the action was refused."));
        return null;
    }

    /// <summary>
    /// Final re-check immediately before a mutating action runs, so a
    /// Stop/expiry that lands between confirmation and execution wins.
    /// </summary>
    private (int, object)? SessionEndedError()
    {
        lock (_gate)
        {
            return _active && DateTimeOffset.Now < _expiresAt
                ? null
                : (403, Error("Control session ended."));
        }
    }

    // ---------- files & apps ----------
    //
    // Confirmation classification (RiskClassifier):
    // - list/read/processes/info/log/screenshot: within the session
    //   permission, no prompt, but rate-limited and audited before
    //   any data is returned.
    // - plain open/launch/write-new-file: SessionAction exemption,
    //   separate from execution and never unlocking it.
    // - interpreter launch or any launch with arguments: Execution.
    // - delete/trash/move/overwrite/close/kill, sensitive writes,
    //   active-content opens, link-crossing mutations: separate
    //   local confirmation every time, exact path (+ real target).
    // Audit entries carry paths and sizes only, never file contents.

    private static bool TryParseBody(Request req, int maxBody, out JsonDocument? doc,
        out (int, object) error)
    {
        doc = null;
        error = default;
        if (req.Oversized || req.Body.Length > maxBody)
        {
            error = (413, Error("Request body too large."));
            return false;
        }
        try
        {
            doc = JsonDocument.Parse(req.Body);
            return true;
        }
        catch
        {
            error = (400, Error("Body must be valid JSON."));
            return false;
        }
    }

    /// <summary>Validates and normalizes an absolute path (see
    /// PathValidation: UNC/device/ADS rejected in any separator
    /// direction). Null + error when invalid.</summary>
    private static string? ValidatePath(string? raw, out (int, object) error)
    {
        string? path = PathValidation.TryValidate(raw, out string message);
        error = path is null ? (400, Error(message)) : default;
        return path;
    }

    private static bool IsDriveRoot(string path) =>
        PathValidation.IsDriveRoot(path);

    /// <summary>
    /// Resolves symlink/junction (reparse point) components of an
    /// already lexically-validated path. Returns the final path the
    /// operation would really touch and whether any reparse point
    /// was crossed. A target that resolves to UNC/device/invalid is
    /// refused (null). Non-existent trailing components (a new file)
    /// resolve through their existing parent chain.
    /// </summary>
    private static string? ResolveReparse(string path, out bool crossed)
    {
        crossed = false;
        string root = path[..3]; // "C:\"
        string current = root;
        string[] segments = path[3..].Split('\\',
            StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            FileSystemInfo? info = Directory.Exists(current)
                ? new DirectoryInfo(current)
                : File.Exists(current) ? new FileInfo(current) : null;
            if (info is null)
            {
                // Rest does not exist yet: append lexically.
                for (int j = i + 1; j < segments.Length; j++)
                    current = Path.Combine(current, segments[j]);
                break;
            }
            if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
                continue;
            crossed = true;
            FileSystemInfo? target;
            try { target = info.ResolveLinkTarget(returnFinalTarget: true); }
            catch { return null; }
            if (target is null) continue; // e.g. cloud placeholder: keep lexical
            string? resolved = PathValidation.TryValidate(
                target.FullName, out _);
            if (resolved is null) return null; // resolves off-machine: refuse
            current = resolved;
        }
        return current;
    }

    /// <summary>Detail suffix naming the real target when a reparse
    /// point was crossed, so confirmation is never about a disguise.</summary>
    private static string ReparseNote(string path, string resolved, bool crossed) =>
        crossed && !string.Equals(path, resolved, StringComparison.OrdinalIgnoreCase)
            ? $"\nReal target (via link/junction): {resolved}"
            : crossed ? "\n(This path crosses a link/junction.)" : "";

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool GetBool(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private (int, object) FilesList(Request req)
    {
        if (!TryParseBody(req, MaxBodyBytes, out var doc, out var error)) return error;
        using (doc)
        {
            string? path = ValidatePath(GetString(doc!.RootElement, "path"), out error);
            if (path is null) return error;
            if (ResolveReparse(path, out _) is null)
                return (400, Error("Path resolves through a link to a network or invalid location."));
            if (!Directory.Exists(path))
                return (404, Error("Directory not found."));

            var entries = new List<object>();
            int total = 0;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(path))
                {
                    total++;
                    if (entries.Count >= MaxListEntries) continue;
                    try
                    {
                        var info = new FileInfo(entry);
                        bool isDir = (info.Attributes & FileAttributes.Directory) != 0;
                        entries.Add(new Dictionary<string, object?>
                        {
                            ["name"] = info.Name,
                            ["path"] = entry,
                            ["isDirectory"] = isDir,
                            ["sizeBytes"] = isDir ? null : info.Length,
                            ["modifiedUtc"] = info.LastWriteTimeUtc.ToString("o")
                        });
                    }
                    catch
                    {
                        // Skip entries that vanish or deny metadata access.
                    }
                }
            }
            catch (Exception ex)
            {
                return (400, Error($"Could not list directory: {ex.Message}"));
            }

            if (PrivacyGate(_fileReadLimiter, "files_list",
                    ("path", path), ("count", total)) is { } gate)
                return gate;
            return (200, Ok(new Dictionary<string, object?>
            {
                ["path"] = path,
                ["entries"] = entries,
                ["total"] = total,
                ["truncated"] = total > entries.Count
            }));
        }
    }

    private (int, object) FilesRead(Request req)
    {
        if (!TryParseBody(req, MaxBodyBytes, out var doc, out var error)) return error;
        using (doc)
        {
            string? path = ValidatePath(GetString(doc!.RootElement, "path"), out error);
            if (path is null) return error;
            if (ResolveReparse(path, out _) is null)
                return (400, Error("Path resolves through a link to a network or invalid location."));
            if (!File.Exists(path))
                return (404, Error("File not found."));

            long size;
            byte[] bytes;
            try
            {
                size = new FileInfo(path).Length;
                int toRead = (int)Math.Min(size, MaxReadFileBytes);
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite);
                bytes = new byte[toRead];
                int offset = 0;
                while (offset < toRead)
                {
                    int read = fs.Read(bytes, offset, toRead - offset);
                    if (read == 0) break;
                    offset += read;
                }
                if (offset < toRead) Array.Resize(ref bytes, offset);
            }
            catch (Exception ex)
            {
                return (400, Error($"Could not read file: {ex.Message}"));
            }

            if (PrivacyGate(_fileReadLimiter, "files_read",
                    ("path", path), ("sizeBytes", size),
                    ("returnedBytes", bytes.Length)) is { } gate)
                return gate;
            return (200, Ok(new Dictionary<string, object?>
            {
                ["path"] = path,
                ["sizeBytes"] = size,
                ["contentBase64"] = Convert.ToBase64String(bytes),
                ["truncated"] = size > bytes.Length
            }));
        }
    }

    private async Task<(int, object)> FilesWriteAsync(Request req)
    {
        if (!TryParseBody(req, MaxWriteBodyBytes, out var doc, out var error)) return error;
        using (doc)
        {
            var root = doc!.RootElement;
            string? path = ValidatePath(GetString(root, "path"), out error);
            if (path is null) return error;
            if (IsDriveRoot(path) || Directory.Exists(path))
                return (400, Error("Path is a directory."));

            byte[] content;
            string? base64 = GetString(root, "contentBase64");
            string? text = GetString(root, "content");
            if (base64 is not null)
            {
                try { content = Convert.FromBase64String(base64); }
                catch { return (400, Error("\"contentBase64\" is not valid base64.")); }
            }
            else if (text is not null)
            {
                content = Encoding.UTF8.GetBytes(text);
            }
            else
            {
                return (400, Error("Missing \"contentBase64\" or \"content\"."));
            }

            string? parent = Path.GetDirectoryName(path);
            if (parent is null || !Directory.Exists(parent))
                return (400, Error("Parent directory does not exist."));

            bool exists = File.Exists(path);
            bool overwrite = GetBool(root, "overwrite");
            if (exists && !overwrite)
                return (409, Error("File already exists. Send \"overwrite\": true to replace it."));

            string? resolved = ResolveReparse(path, out bool crossed);
            if (resolved is null)
                return (400, Error("Path resolves through a link to a network or invalid location."));

            // Classification: plain new file = session action;
            // overwrite, executable/script/shortcut type, sensitive
            // destination (Startup, Mem data, WebView2, system), or
            // a crossed link/junction = always confirm, every time.
            var kind = crossed
                ? ConfirmKind.Always
                : RiskClassifier.ClassifyWrite(resolved, exists);
            string contentHash = Convert.ToHexString(
                SHA256.HashData(content))[..12].ToLowerInvariant();
            string ext = PathValidation.EffectiveExtension(path);
            var denied = await ConfirmAsync(
                exists ? "Allow overwriting file?" : "Allow writing file?",
                exists
                    ? "The paired assistant wants to OVERWRITE this existing file:"
                    : "The paired assistant wants to write a new file:",
                $"{path}\n({content.Length:N0} bytes" +
                (ext.Length > 0 ? $", type {ext}" : ", no extension") +
                $", SHA-256 {contentHash}…)" +
                ReparseNote(path, resolved, crossed),
                kind: kind);
            if (denied is not null)
            {
                _audit.Write("files_write_denied", ("path", path), ("overwrite", exists));
                return denied.Value;
            }

            if (SessionEndedError() is { } writeEnded) return writeEnded;
            try
            {
                // Write to a sibling temp file, then move into place so a
                // failure never leaves a half-written target.
                string temp = path + $".mem-{Guid.NewGuid():N}.tmp";
                await File.WriteAllBytesAsync(temp, content);
                try
                {
                    File.Move(temp, path, overwrite: exists);
                }
                catch
                {
                    try { File.Delete(temp); } catch { }
                    throw;
                }
            }
            catch (Exception ex)
            {
                _audit.Write("files_write_failed", ("path", path),
                    ("error", ex.GetType().Name));
                return (400, Error($"Could not write file: {ex.Message}"));
            }

            _audit.Write("files_write", ("path", path),
                ("sizeBytes", content.Length), ("overwrite", exists));
            return (200, Ok(new Dictionary<string, object?>
            {
                ["path"] = path,
                ["sizeBytes"] = content.Length,
                ["overwritten"] = exists
            }));
        }
    }

    private async Task<(int, object)> FilesMoveAsync(Request req)
    {
        if (!TryParseBody(req, MaxBodyBytes, out var doc, out var error)) return error;
        using (doc)
        {
            var root = doc!.RootElement;
            string? from = ValidatePath(GetString(root, "from"), out error);
            if (from is null) return error;
            string? to = ValidatePath(GetString(root, "to"), out error);
            if (to is null) return error;
            if (IsDriveRoot(from))
                return (400, Error("Refusing to move a drive root."));
            bool isDir = Directory.Exists(from);
            if (!isDir && !File.Exists(from))
                return (404, Error("Source not found."));
            bool destExists = File.Exists(to) || Directory.Exists(to);
            bool overwrite = GetBool(root, "overwrite");
            if (destExists && !overwrite)
                return (409, Error("Destination already exists. Send \"overwrite\": true to replace it."));
            if (isDir && destExists)
                return (409, Error("Refusing to overwrite an existing path with a directory move."));
            string? parent = Path.GetDirectoryName(to);
            if (parent is null || !Directory.Exists(parent))
                return (400, Error("Destination directory does not exist."));

            string? fromResolved = ResolveReparse(from, out bool fromCrossed);
            string? toResolved = ResolveReparse(to, out bool toCrossed);
            if (fromResolved is null || toResolved is null)
                return (400, Error("Path resolves through a link to a network or invalid location."));
            var denied = await ConfirmAsync(
                "Allow moving?",
                "The paired assistant wants to move this path:",
                $"From: {from}\nTo:   {to}" +
                (destExists ? "\n(The destination exists and will be replaced.)" : "") +
                ReparseNote(from, fromResolved, fromCrossed) +
                ReparseNote(to, toResolved, toCrossed),
                kind: ConfirmKind.Always);
            if (denied is not null)
            {
                _audit.Write("files_move_denied", ("from", from), ("to", to));
                return denied.Value;
            }

            if (SessionEndedError() is { } moveEnded) return moveEnded;
            try
            {
                if (isDir) Directory.Move(from, to);
                else File.Move(from, to, overwrite: destExists);
            }
            catch (Exception ex)
            {
                _audit.Write("files_move_failed", ("from", from), ("to", to),
                    ("error", ex.GetType().Name));
                return (400, Error($"Could not move: {ex.Message}"));
            }

            _audit.Write("files_move", ("from", from), ("to", to),
                ("overwrite", destExists));
            return (200, Ok(new Dictionary<string, object?>
            {
                ["from"] = from,
                ["to"] = to
            }));
        }
    }

    private async Task<(int, object)> FilesDeleteAsync(Request req)
    {
        if (!TryParseBody(req, MaxBodyBytes, out var doc, out var error)) return error;
        using (doc)
        {
            var root = doc!.RootElement;
            string? path = ValidatePath(GetString(root, "path"), out error);
            if (path is null) return error;
            if (IsDriveRoot(path))
                return (400, Error("Refusing to delete a drive root."));
            bool isDir = Directory.Exists(path);
            if (!isDir && !File.Exists(path))
                return (404, Error("Path not found."));
            bool recursive = GetBool(root, "recursive");
            if (isDir && !recursive)
                return (400, Error("Path is a directory. Send \"recursive\": true to delete it with its contents."));

            string? resolved = ResolveReparse(path, out bool crossed);
            if (resolved is null)
                return (400, Error("Path resolves through a link to a network or invalid location."));
            var denied = await ConfirmAsync(
                "Allow deleting?",
                isDir
                    ? "The paired assistant wants to PERMANENTLY delete this directory and everything in it:"
                    : "The paired assistant wants to PERMANENTLY delete this file:",
                path + ReparseNote(path, resolved, crossed),
                kind: ConfirmKind.Always);
            if (denied is not null)
            {
                _audit.Write("files_delete_denied", ("path", path));
                return denied.Value;
            }

            if (SessionEndedError() is { } deleteEnded) return deleteEnded;
            try
            {
                if (isDir) Directory.Delete(path, recursive: true);
                else File.Delete(path);
            }
            catch (Exception ex)
            {
                _audit.Write("files_delete_failed", ("path", path),
                    ("error", ex.GetType().Name));
                return (400, Error($"Could not delete: {ex.Message}"));
            }

            _audit.Write("files_delete", ("path", path), ("isDirectory", isDir));
            return (200, Ok(new Dictionary<string, object?> { ["path"] = path }));
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr Hwnd;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;
        public bool AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct op);

    private async Task<(int, object)> FilesTrashAsync(Request req)
    {
        if (!TryParseBody(req, MaxBodyBytes, out var doc, out var error)) return error;
        using (doc)
        {
            string? path = ValidatePath(GetString(doc!.RootElement, "path"), out error);
            if (path is null) return error;
            if (IsDriveRoot(path))
                return (400, Error("Refusing to trash a drive root."));
            if (!File.Exists(path) && !Directory.Exists(path))
                return (404, Error("Path not found."));

            string? resolved = ResolveReparse(path, out bool crossed);
            if (resolved is null)
                return (400, Error("Path resolves through a link to a network or invalid location."));
            var denied = await ConfirmAsync(
                "Allow moving to Recycle Bin?",
                "The paired assistant wants to move this path to the Recycle Bin:",
                path + ReparseNote(path, resolved, crossed),
                kind: ConfirmKind.Always);
            if (denied is not null)
            {
                _audit.Write("files_trash_denied", ("path", path));
                return denied.Value;
            }

            if (SessionEndedError() is { } trashEnded) return trashEnded;
            // FO_DELETE (3) with FOF_ALLOWUNDO sends to the Recycle Bin.
            var op = new ShFileOpStruct
            {
                Func = 3,
                From = path + "\0",
                Flags = 0x0040 | 0x0010 | 0x0004 // ALLOWUNDO | NOCONFIRMATION | SILENT
            };
            int result = SHFileOperation(ref op);
            if (result != 0 || op.AnyOperationsAborted)
            {
                _audit.Write("files_trash_failed", ("path", path), ("code", result));
                return (400, Error($"Could not move to Recycle Bin (code {result})."));
            }

            _audit.Write("files_trash", ("path", path));
            return (200, Ok(new Dictionary<string, object?> { ["path"] = path }));
        }
    }

    private async Task<(int, object)> FilesOpenAsync(Request req)
    {
        if (!TryParseBody(req, MaxBodyBytes, out var doc, out var error)) return error;
        using (doc)
        {
            string? path = ValidatePath(GetString(doc!.RootElement, "path"), out error);
            if (path is null) return error;
            if (!File.Exists(path) && !Directory.Exists(path))
                return (404, Error("Path not found."));
            string? resolved = ResolveReparse(path, out bool crossed);
            if (resolved is null)
                return (400, Error("Path resolves through a link to a network or invalid location."));
            if (PathValidation.HasExecutableExtension(path) ||
                PathValidation.HasExecutableExtension(resolved))
            {
                // Opening an executable/script/shortcut with the shell
                // handler would run code, bypassing /exec confirmation
                // rules — including disguised as a link to one.
                // Refuse outright, like direct launch does.
                WriteFailureAudit($"files_open_rejected:{path}",
                    "files_open_rejected", ("path", path),
                    ("reason", "executable_extension"));
                return (400, Error(
                    "Executable, script, and shortcut files cannot be " +
                    "opened this way; use the execution endpoints."));
            }

            var denied = await ConfirmAsync(
                "Allow opening?",
                "The paired assistant wants to open this path with its default app:",
                path + ReparseNote(path, resolved, crossed),
                kind: crossed
                    ? ConfirmKind.Always
                    : RiskClassifier.ClassifyOpen(resolved));
            if (denied is not null)
            {
                _audit.Write("files_open_denied", ("path", path));
                return denied.Value;
            }

            if (SessionEndedError() is { } openEnded) return openEnded;
            try
            {
                using var opened = Process.Start(
                    new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _audit.Write("files_open_failed", ("path", path),
                    ("error", ex.GetType().Name));
                return (400, Error($"Could not open: {ex.Message}"));
            }

            _audit.Write("files_open", ("path", path));
            return (200, Ok(new Dictionary<string, object?> { ["path"] = path }));
        }
    }

    private async Task<(int, object)> AppsLaunchAsync(Request req)
    {
        if (!TryParseBody(req, MaxBodyBytes, out var doc, out var error)) return error;
        using (doc)
        {
            var root = doc!.RootElement;
            string? program = GetString(root, "program") ??
                              GetString(root, "fileName") ??
                              GetString(root, "command");
            if (string.IsNullOrWhiteSpace(program))
                return (400, Error("Missing \"program\"."));
            program = program.Trim();
            // Trailing dots/spaces are stripped by Windows, so
            // "powershell.exe." would dodge name checks: refuse.
            if (program.EndsWith('.') || program.EndsWith(' '))
                return (400, Error("Program name must not end with a dot or space."));
            string ext = PathValidation.EffectiveExtension(program);
            if (ext.Length > 0 && ext is not (".exe" or ".com"))
                return (400, Error(
                    "Only .exe/.com programs are launched directly; " +
                    "scripts and handlers go through the execution endpoints."));
            // A program given as a path must be a validated absolute
            // local path, and its real (link-resolved) name is what
            // gets classified — a link named "notes.exe" pointing at
            // PowerShell is still PowerShell.
            string classifyAs = program;
            if (program.Contains('\\') || program.Contains('/'))
            {
                string? valid = ValidatePath(program, out error);
                if (valid is null) return error;
                string? resolved = ResolveReparse(valid, out _);
                if (resolved is null)
                    return (400, Error("Program resolves through a link to a network or invalid location."));
                program = valid;
                classifyAs = resolved;
            }

            var args = new List<string>();
            if (root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var item in a.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        return (400, Error("\"args\" must be an array of strings."));
                    args.Add(item.GetString() ?? "");
                }
            string? argumentsText = GetString(root, "arguments");
            bool hasArguments = args.Count > 0 ||
                !string.IsNullOrWhiteSpace(argumentsText);

            // Interpreter or any arguments = execution, with the
            // execution exemption rules; only a plain program with
            // no arguments is a session action.
            var kind = RiskClassifier.ClassifyLaunch(classifyAs, hasArguments);
            string display = argumentsText is not null
                ? $"{program} {argumentsText}"
                : string.Join(" ", new[] { program }.Concat(args.Select(QuoteForDisplay)));
            var denied = await ConfirmAsync(
                kind == ConfirmKind.Execution
                    ? "Allow running program?"
                    : "Allow launching program?",
                kind == ConfirmKind.Execution
                    ? "The paired assistant wants to RUN this program " +
                      "(interpreter or arguments — treated as command execution):"
                    : "The paired assistant wants to launch this program:",
                display,
                kind: kind);
            if (denied is not null)
            {
                _audit.Write("apps_launch_denied",
                    ("program", Path.GetFileName(program)));
                return denied.Value;
            }

            if (SessionEndedError() is { } launchEnded) return launchEnded;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = program,
                    UseShellExecute = false
                };
                if (argumentsText is not null)
                    psi.Arguments = argumentsText;
                else
                    foreach (string arg in args) psi.ArgumentList.Add(arg);
                using var process = Process.Start(psi);
                int pid = process?.Id ?? 0;
                _audit.Write("apps_launch",
                    ("program", Path.GetFileName(program)), ("pid", pid));
                return (200, Ok(new Dictionary<string, object?>
                {
                    ["program"] = program,
                    ["pid"] = pid
                }));
            }
            catch (Exception ex)
            {
                _audit.Write("apps_launch_failed",
                    ("program", Path.GetFileName(program)),
                    ("error", ex.GetType().Name));
                return (400, Error($"Could not launch: {ex.Message}"));
            }
        }
    }

    private (int, object) AppsProcesses()
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    string? path = null;
                    try { path = process.MainModule?.FileName; } catch { }
                    list.Add(new Dictionary<string, object?>
                    {
                        ["pid"] = process.Id,
                        ["name"] = process.ProcessName,
                        ["path"] = path,
                        ["workingSetBytes"] = process.WorkingSet64,
                        ["windowTitle"] = process.MainWindowTitle
                    });
                }
                catch
                {
                    // Process exited while listing; skip it.
                }
            }
        }
        list.Sort((x, y) =>
            ((long)y["workingSetBytes"]!).CompareTo((long)x["workingSetBytes"]!));
        if (PrivacyGate(_processLimiter, "apps_processes",
                ("count", list.Count)) is { } gate)
            return gate;
        return (200, Ok(new Dictionary<string, object?>
        {
            ["processes"] = list.Take(300).ToList(),
            ["total"] = list.Count
        }));
    }

    private async Task<(int, object)> AppsCloseAsync(Request req, bool kill)
    {
        if (!TryParseBody(req, MaxBodyBytes, out var doc, out var error)) return error;
        using (doc)
        {
            var root = doc!.RootElement;
            if (!root.TryGetProperty("pid", out var pidElement) ||
                !pidElement.TryGetInt32(out int pid) || pid <= 0)
                return (400, Error("Missing or invalid \"pid\"."));
            if (pid == Environment.ProcessId)
                return (400, Error("Refusing to close Mem itself."));

            Process process;
            try
            {
                process = Process.GetProcessById(pid);
            }
            catch
            {
                return (404, Error("Process not found."));
            }

            using (process)
            {
                DateTime startTime;
                try { startTime = process.StartTime; }
                catch { return (404, Error("Process not found.")); }
                string name = process.ProcessName;
                string title = "";
                try { title = process.MainWindowTitle; } catch { }

                var denied = await ConfirmAsync(
                    kill ? "Allow killing process?" : "Allow closing process?",
                    kill
                        ? "The paired assistant wants to KILL this process (unsaved work may be lost):"
                        : "The paired assistant wants to close this process:",
                    $"{name} (PID {pid})" +
                    (string.IsNullOrWhiteSpace(title) ? "" : $"\nWindow: {title}"),
                    kind: ConfirmKind.Always);
                if (denied is not null)
                {
                    _audit.Write(kill ? "apps_kill_denied" : "apps_close_denied",
                        ("pid", pid), ("name", name));
                    return denied.Value;
                }

                if (SessionEndedError() is { } closeEnded) return closeEnded;
                // PID-reuse guard: the process confirmed must be the
                // process acted on.
                try
                {
                    if (process.HasExited || process.StartTime != startTime)
                        return (409, Error("Process changed since confirmation; nothing was done."));
                }
                catch
                {
                    return (409, Error("Process changed since confirmation; nothing was done."));
                }
                bool done;
                try
                {
                    if (kill)
                    {
                        process.Kill(entireProcessTree: true);
                        done = process.WaitForExit(5000);
                    }
                    else
                    {
                        done = process.CloseMainWindow() && process.WaitForExit(5000);
                    }
                }
                catch (Exception ex)
                {
                    _audit.Write(kill ? "apps_kill_failed" : "apps_close_failed",
                        ("pid", pid), ("name", name), ("error", ex.GetType().Name));
                    return (400, Error($"Could not {(kill ? "kill" : "close")} process: {ex.Message}"));
                }

                _audit.Write(kill ? "apps_kill" : "apps_close",
                    ("pid", pid), ("name", name), ("done", done));
                return (200, Ok(new Dictionary<string, object?>
                {
                    ["pid"] = pid,
                    ["name"] = name,
                    [kill ? "killed" : "closed"] = done
                }));
            }
        }
    }

    private sealed record ExecResult(
        string Stdout, string Stderr, int ExitCode, bool TimedOut, bool Truncated);

    private static Dictionary<string, object?> ExecPayload(ExecResult r) => new()
    {
        ["stdout"] = r.Stdout,
        ["stderr"] = r.Stderr,
        ["exitCode"] = r.ExitCode,
        ["timedOut"] = r.TimedOut,
        ["truncated"] = r.Truncated
    };

    private async Task<ExecResult> RunProcessAsync(ProcessStartInfo psi, int timeoutMs)
    {
        using var process = new Process { StartInfo = psi };
        // Start + register atomically with the session check: Stop()
        // flips _active under the same lock before enumerating _running,
        // so a command either registers in time to be killed by Stop or
        // sees the session ended and never starts.
        lock (_gate)
        {
            if (!_active || DateTimeOffset.Now >= _expiresAt)
                throw new InvalidOperationException("Control session ended.");
            process.Start();
            _running.Add(process);
        }
        try
        {
            return await RunProcessCoreAsync(process, timeoutMs);
        }
        finally
        {
            lock (_gate) _running.Remove(process);
        }
    }

    private static async Task<ExecResult> RunProcessCoreAsync(Process process, int timeoutMs)
    {
        using var readerCts = new CancellationTokenSource();
        var stdoutTask = ReadCappedAsync(process.StandardOutput, readerCts.Token);
        var stderrTask = ReadCappedAsync(process.StandardError, readerCts.Token);

        bool timedOut = false;
        using var timeoutCts = new CancellationTokenSource(timeoutMs);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(); } catch { }
        }

        // A grandchild process inheriting the output pipes could keep
        // the readers open forever after the child exits; give them a
        // short grace period, then stop reading and return what we have.
        readerCts.CancelAfter(TimeSpan.FromSeconds(2));
        var (stdout, stdoutTruncated) = await stdoutTask;
        var (stderr, stderrTruncated) = await stderrTask;
        int exitCode;
        try { exitCode = timedOut ? -1 : process.ExitCode; }
        catch { exitCode = -1; }
        return new ExecResult(stdout, stderr, exitCode, timedOut,
            stdoutTruncated || stderrTruncated);
    }

    private static async Task<(string Text, bool Truncated)> ReadCappedAsync(
        StreamReader reader, CancellationToken token)
    {
        var sb = new StringBuilder();
        var buffer = new char[8192];
        bool truncated = false;
        try
        {
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token)) > 0)
        {
            if (sb.Length + read <= MaxOutputChars)
            {
                sb.Append(buffer, 0, read);
            }
            else
            {
                int room = MaxOutputChars - sb.Length;
                if (room > 0) sb.Append(buffer, 0, room);
                truncated = true;
                // Keep draining so the process never blocks on a full pipe.
            }
        }
        }
        catch (OperationCanceledException)
        {
            truncated = true;
        }
        return (sb.ToString(), truncated);
    }
}
