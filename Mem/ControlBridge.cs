using System.Diagnostics;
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
    private readonly AuditFailureAggregator _failureAudit = new();
    private string? _lastFailure;
    private bool _warnedTwoMinutes;

    /// <summary>Ask the user locally to approve pairing from this source. True = allow.</summary>
    public Func<IPAddress, Task<bool>>? PairApprovalRequested { get; set; }

    /// <summary>Ask the user locally to confirm an exact command. (title, message, detail) -> allow.</summary>
    public Func<string, string, string, Task<bool>>? ConfirmRequested { get; set; }

    /// <summary>Whether execution confirmations are reduced to once per session.</summary>
    public Func<bool> ReduceConfirmations { get; set; } = () => true;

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
            _warnedTwoMinutes = false;
        }

        _pairLimiter.Reset();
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
        StateChanged?.Invoke();
    }

    private void ScheduleExpiry(int generation, DateTimeOffset expiresAt)
    {
        _ = Task.Run(async () =>
        {
            var delay = expiresAt - DateTimeOffset.Now;
            if (delay > TimeSpan.Zero)
            {
                try { await Task.Delay(delay); } catch { return; }
            }
            // Atomic check under the same lock: a stale timer from before an
            // extension (different generation) must never stop the session.
            bool shouldStop;
            lock (_gate)
            {
                shouldStop = _active && _generation == generation &&
                             DateTimeOffset.Now >= _expiresAt;
            }
            if (shouldStop) Stop("expired");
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
            if (!_clientGate.Wait(0))
            {
                client.Dispose(); // too many concurrent connections
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleClientAsync(client); }
                finally { _clientGate.Release(); }
            });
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
                await WriteResponseAsync(stream, status, payload);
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

        if (head.ExpectContinue)
        {
            byte[] cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(cont);
        }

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

    private static async Task WriteResponseAsync(NetworkStream stream, int status, object payload)
    {
        string reason = status switch
        {
            200 => "OK", 400 => "Bad Request", 401 => "Unauthorized",
            403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed",
            409 => "Conflict", 413 => "Payload Too Large", 429 => "Too Many Requests",
            500 => "Internal Server Error",
            _ => "Error"
        };
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload);
        string head = $"HTTP/1.1 {status} {reason}\r\n" +
                      "Content-Type: application/json; charset=utf-8\r\n" +
                      $"Content-Length: {body.Length}\r\n" +
                      "Cache-Control: no-store\r\n" +
                      "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    private static object Ok(object data) => new Dictionary<string, object?>
    {
        ["ok"] = true,
        ["data"] = data
    };

    private static object Error(string message) => new Dictionary<string, object?>
    {
        ["ok"] = false,
        ["error"] = message
    };

    // ---------- routing ----------

    private async Task<(int Status, object Payload)> RouteAsync(Request req, IPAddress remote)
    {
        string path = req.Path.TrimEnd('/');
        if (path.Length == 0) path = "/";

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
                _ when path is "/health" or "/pair" or "/info" or "/log"
                        or "/screen/screenshot" or "/exec/powershell" or "/exec/run"
                        or "/files/list" or "/files/read" or "/files/write"
                        or "/files/move" or "/files/delete" or "/files/trash"
                        or "/files/open" or "/apps/launch" or "/apps/processes"
                        or "/apps/close" or "/apps/kill"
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

    private (int, object) Health()
    {
        lock (_gate)
        {
            return (200, Ok(new Dictionary<string, object?>
            {
                ["status"] = "ok",
                ["control"] = !_active ? "off" : _pairedSource is null ? "waiting" : "on",
                ["paired"] = _pairedSource is not null,
                ["expiresAt"] = _active ? _expiresAt.ToString("o") : null,
                ["port"] = Port,
                ["auditHealthy"] = _audit.Healthy,
                ["lastFailure"] = _lastFailure
            }));
        }
    }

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

        _audit.Write("info");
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
        var entries = _audit.ReadRecent(100);
        return (200, Ok(new Dictionary<string, object?> { ["entries"] = entries }));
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
        _audit.Write("screenshot", ("width", bounds.Width), ("height", bounds.Height));
        return (200, Ok(new Dictionary<string, object?>
        {
            ["pngBase64"] = Convert.ToBase64String(ms.ToArray()),
            ["width"] = bounds.Width,
            ["height"] = bounds.Height
        }));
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

        // Run from a per-user temp file so the script is exact at any size.
        string tempFile = Path.Combine(Path.GetTempPath(),
            $"mem-{Guid.NewGuid():N}.ps1");
        try
        {
            await File.WriteAllTextAsync(tempFile, script, new UTF8Encoding(true));
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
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
            try { File.Delete(tempFile); } catch { }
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
    // Confirmation classification:
    // - list/read/processes: within the session permission, no prompt.
    // - open/launch/write-new-file: SessionAction exemption, separate
    //   from execution and never unlocking it.
    // - delete/trash/move/overwrite/close/kill: separate local confirmation
    //   every time, showing the exact path or process name + pid.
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

            _audit.Write("files_list", ("path", path), ("count", total));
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

            _audit.Write("files_read", ("path", path), ("sizeBytes", size),
                ("returnedBytes", bytes.Length));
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

            // New file: session-exemptible. Overwrite: always confirm.
            var denied = await ConfirmAsync(
                exists ? "Allow overwriting file?" : "Allow writing file?",
                exists
                    ? "The paired assistant wants to OVERWRITE this existing file:"
                    : "The paired assistant wants to write a new file:",
                $"{path}\n({content.Length:N0} bytes)",
                kind: exists ? ConfirmKind.Always : ConfirmKind.SessionAction);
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

            var denied = await ConfirmAsync(
                "Allow moving?",
                "The paired assistant wants to move this path:",
                $"From: {from}\nTo:   {to}" +
                (destExists ? "\n(The destination exists and will be replaced.)" : ""),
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

            var denied = await ConfirmAsync(
                "Allow deleting?",
                isDir
                    ? "The paired assistant wants to PERMANENTLY delete this directory and everything in it:"
                    : "The paired assistant wants to PERMANENTLY delete this file:",
                path,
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

            var denied = await ConfirmAsync(
                "Allow moving to Recycle Bin?",
                "The paired assistant wants to move this path to the Recycle Bin:",
                path,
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
            if (PathValidation.HasExecutableExtension(path))
            {
                // Opening an executable/script/shortcut with the shell
                // handler would run code, bypassing /exec confirmation
                // rules. Refuse outright, like direct launch does.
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
                path,
                kind: ConfirmKind.SessionAction);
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
            string ext = Path.GetExtension(program).ToLowerInvariant();
            if (ext is ".bat" or ".cmd" or ".ps1")
                return (400, Error("Batch and script files are not launched directly; use /exec/powershell."));

            var args = new List<string>();
            if (root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var item in a.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        return (400, Error("\"args\" must be an array of strings."));
                    args.Add(item.GetString() ?? "");
                }
            string? argumentsText = GetString(root, "arguments");

            string display = argumentsText is not null
                ? $"{program} {argumentsText}"
                : string.Join(" ", new[] { program }.Concat(args.Select(QuoteForDisplay)));
            var denied = await ConfirmAsync(
                "Allow launching program?",
                "The paired assistant wants to launch this program:",
                display,
                kind: ConfirmKind.SessionAction);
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
        _audit.Write("apps_processes", ("count", list.Count));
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
