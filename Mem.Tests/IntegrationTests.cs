using System.Text.Json;
using Mem;

// Item 6 (bridge integration tests), pipeline level.
//
// The live ControlBridge is WinForms-coupled (dialogs, tray, UIA) and
// cannot be instantiated on Linux/CI-ubuntu, and driving it for real
// needs an owner-enabled temporary session on Windows. What CAN be
// proven anywhere, and what these tests prove, is the exact decision
// pipeline a bridge request travels through, composed from the same
// production units the bridge calls, in the same order:
//   parse head -> browser-origin/Host guard -> session timing ->
//   risk classification -> split exemption -> path validation.
// A regression in any joint (e.g. an open approval unlocking
// execution, or a browser Origin slipping past) fails here.
// The remaining live-socket/dialog part is itemised in
// docs/ui-matrix.md as a Windows-only manual/CI step; it is NOT
// claimed as covered by this file.
internal static class IntegrationTests
{
    private const string ListenAddress = "100.64.0.10"; // synthetic
    private const int Port = 8765;

    // Mirrors the bridge's pre-auth gate: a request is admissible to
    // the authenticated stage only if the head parses strictly, no
    // browser Origin/Referer is present, and Host names exactly the
    // bound Tailscale address:port.
    private static RequestHead? Admit(string rawHead)
    {
        var head = HttpRequestParser.ParseHead(rawHead);
        if (head is null) return null;
        if (OriginHostGuard.HasBrowserOrigin(head.Headers)) return null;
        if (!OriginHostGuard.IsHostAllowed(head.Headers, ListenAddress, Port))
            return null;
        return head;
    }

    public static void Run(Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

        // --- full request admission pipeline ---
        check("integration: clean bridge request admitted",
            Admit("POST /exec/powershell HTTP/1.1\r\n" +
                  $"Host: {ListenAddress}:{Port}\r\n" +
                  "Authorization: Bearer synthetic\r\n" +
                  "Content-Length: 2") is { Method: "POST", Path: "/exec/powershell" });
        check("integration: browser Origin refused before auth",
            Admit("POST /exec/powershell HTTP/1.1\r\n" +
                  $"Host: {ListenAddress}:{Port}\r\n" +
                  "Origin: https://evil.example\r\n" +
                  "Authorization: Bearer synthetic") is null);
        check("integration: DNS-rebinding Host refused",
            Admit("GET /health HTTP/1.1\r\nHost: evil.example:8765") is null);
        check("integration: smuggled duplicate Authorization refused",
            Admit("GET /info HTTP/1.1\r\n" +
                  $"Host: {ListenAddress}:{Port}\r\n" +
                  "Authorization: Bearer a\r\nAuthorization: Bearer b") is null);
        check("integration: query string cannot disguise the route",
            Admit("GET /health?next=/exec/powershell HTTP/1.1\r\n" +
                  $"Host: {ListenAddress}:{Port}") is { Path: "/health" });

        // --- session lifecycle: enable -> approve open -> execution
        //     still asks -> approve execution -> extend -> expire ->
        //     exemptions reset with the session ---
        {
            var exemptions = new SessionExemptions();
            var expires = now.AddMinutes(15);
            check("integration: fresh session asks for everything",
                !exemptions.IsExempt(ConfirmKind.SessionAction, true) &&
                !exemptions.IsExempt(ConfirmKind.Execution, true));

            // Owner approves opening a text file (session action).
            var openKind = RiskClassifier.ClassifyOpen(@"C:\Users\f\notes.txt");
            exemptions.Grant(openKind, reduceConfirmations: true);
            check("integration: open approval covers later opens",
                exemptions.IsExempt(
                    RiskClassifier.ClassifyOpen(@"C:\Users\f\other.txt"), true));
            check("integration: open approval does NOT cover PowerShell",
                !exemptions.IsExempt(
                    RiskClassifier.ClassifyLaunch("powershell.exe", false), true));
            check("integration: open approval does NOT cover delete",
                !exemptions.IsExempt(ConfirmKind.Always, true));

            // Owner then approves one execution explicitly.
            exemptions.Grant(
                RiskClassifier.ClassifyLaunch("powershell.exe", false),
                reduceConfirmations: true);
            check("integration: execution approval covers execution only",
                exemptions.IsExempt(ConfirmKind.Execution, true) &&
                !exemptions.IsExempt(ConfirmKind.Always, true));

            // Extend inside the cap, then expiry ends everything.
            var extended = SessionTiming.Extend(now, expires);
            check("integration: extend adds 15 within cap",
                extended == now.AddMinutes(30));
            check("integration: session live before deadline, dead at it",
                !SessionTiming.IsExpired(now.AddMinutes(29), extended!.Value) &&
                SessionTiming.IsExpired(now.AddMinutes(30), extended.Value));
            exemptions.Reset();
            check("integration: session end clears both exemptions",
                !exemptions.IsExempt(ConfirmKind.Execution, true) &&
                !exemptions.IsExempt(ConfirmKind.SessionAction, true));
        }

        // --- write pipeline: validate path, then classify risk ---
        {
            string? ok = PathValidation.TryValidate(
                @"C:\Users\f\notes.txt", out _);
            check("integration: plain new-file write is a session action",
                ok is not null &&
                RiskClassifier.ClassifyWrite(ok, exists: false)
                    == ConfirmKind.SessionAction);
            string? script = PathValidation.TryValidate(
                @"C:\Users\f\run.ps1", out _);
            check("integration: script write always asks",
                script is not null &&
                RiskClassifier.ClassifyWrite(script, exists: false)
                    == ConfirmKind.Always);
            check("integration: UNC write never reaches classification",
                PathValidation.TryValidate(@"\\attacker\share\x.txt", out _)
                    is null);
            check("integration: overwrite always asks even for .txt",
                RiskClassifier.ClassifyWrite(@"C:\Users\f\notes.txt",
                    exists: true) == ConfirmKind.Always);
        }

        // --- pairing flood + audit aggregation under load ---
        {
            var limiter = new PairingRateLimiter();
            var audit = new AuditFailureAggregator();
            int promptsShown = 0, auditWritten = 0;
            for (int i = 0; i < 50; i++)
            {
                var t = now.AddSeconds(i);
                if (limiter.RetryAfterSeconds(t) == 0)
                {
                    limiter.RecordPrompt(t);
                    limiter.RecordDenial(t);
                    promptsShown++;
                }
                if (audit.ShouldWrite("pair:denied", t, out _))
                    auditWritten++;
            }
            check("integration: pairing flood shows at most a few prompts",
                promptsShown <= PairingRateLimiter.MaxPrompts);
            check("integration: audit flood folds to one entry per window",
                auditWritten == 1);
        }

        // --- settings round-trip: serialize -> corrupt fields ->
        //     deserialize -> normalize -> describe import changes ---
        {
            var original = new AppSettings
            {
                InterfaceFontSize = 12,
                LastUrl = "https://muse.ai/chat/abc",
                DownloadFolder = @"D:\Downloads"
            };
            string json = JsonSerializer.Serialize(original);
            var restored = JsonSerializer.Deserialize<AppSettings>(json)!;
            restored.Normalize();
            check("integration: settings JSON round-trip is stable",
                restored.InterfaceFontSize == 12 &&
                restored.LastUrl == "https://muse.ai/chat/abc" &&
                restored.DownloadFolder == @"D:\Downloads" &&
                restored.DescribeChanges(original).Count == 0);

            // A hand-edited / imported file with hostile values must
            // be neutralised by Normalize before it can take effect.
            string hostile = json
                .Replace("https://muse.ai/chat/abc",
                    "https://muse.ai.evil.example/phish")
                .Replace(@"D:\\Downloads", @"\\\\attacker\\share");
            var imported = JsonSerializer.Deserialize<AppSettings>(hostile)!;
            imported.Normalize();
            check("integration: hostile import neutralised by Normalize",
                imported.LastUrl is null && imported.DownloadFolder is null);
        }

        // --- privacy limiter + idle stop composed ---
        {
            var reads = new SlidingWindowLimiter(2, TimeSpan.FromMinutes(1));
            check("integration: privacy reads budgeted then refused",
                reads.TryAcquire(now, out _) &&
                reads.TryAcquire(now, out _) &&
                !reads.TryAcquire(now, out int retry) && retry > 0);
            check("integration: idle session stops at 30 minutes",
                IdlePolicy.IsIdleTooLong(now, now.AddMinutes(30)) &&
                !IdlePolicy.IsIdleTooLong(now, now.AddMinutes(29)));
        }
    }
}
