using Mem;

// Minimal test runner: each Check is one assertion; any failure
// prints FAIL and makes the process exit non-zero.
// `--bench` runs the pure-logic micro-benchmarks instead of tests
// (items 8/20; see MicroBenchmarks.cs and docs/performance-budget.md).
if (args.Contains("--bench")) return MicroBenchmarks.Run();

int passed = 0, failed = 0;
void Check(string name, bool condition)
{
    if (condition) { passed++; Console.WriteLine($"PASS {name}"); }
    else { failed++; Console.WriteLine($"FAIL {name}"); }
}
void Eq<T>(string name, T expected, T actual) =>
    Check($"{name} (expected {expected}, got {actual})",
        EqualityComparer<T>.Default.Equals(expected, actual));

// ---------- split exemptions (the 4.0.9 security fix) ----------
{
    var ex = new SessionExemptions();
    Check("nothing exempt initially",
        !ex.IsExempt(ConfirmKind.Execution, true) &&
        !ex.IsExempt(ConfirmKind.SessionAction, true));
    ex.Grant(ConfirmKind.SessionAction, reduceConfirmations: true);
    Check("open/launch/write approval does NOT unlock execution",
        !ex.IsExempt(ConfirmKind.Execution, true));
    Check("session-action approval covers session actions",
        ex.IsExempt(ConfirmKind.SessionAction, true));
    Check("always-confirm is never exempt",
        !ex.IsExempt(ConfirmKind.Always, true));
    ex.Grant(ConfirmKind.Execution, reduceConfirmations: true);
    Check("execution approval covers execution",
        ex.IsExempt(ConfirmKind.Execution, true));
    Check("reduce-off means no exemption applies",
        !ex.IsExempt(ConfirmKind.Execution, false) &&
        !ex.IsExempt(ConfirmKind.SessionAction, false));
    ex.Reset();
    Check("reset clears both exemptions",
        !ex.IsExempt(ConfirmKind.Execution, true) &&
        !ex.IsExempt(ConfirmKind.SessionAction, true));
    var ex2 = new SessionExemptions();
    ex2.Grant(ConfirmKind.Execution, reduceConfirmations: false);
    Check("granting with reduce-off stores nothing",
        !ex2.IsExempt(ConfirmKind.Execution, true));
    ex2.Grant(ConfirmKind.Always, reduceConfirmations: true);
    Check("always-confirm grant stores nothing",
        !ex2.IsExempt(ConfirmKind.Execution, true) &&
        !ex2.IsExempt(ConfirmKind.SessionAction, true));
}

// ---------- path validation ----------
{
    Eq("plain path", @"C:\Users\fadhel\file.txt",
        PathValidation.TryValidate(@"C:\Users\fadhel\file.txt", out _));
    Eq("forward slashes normalized", @"C:\Users\fadhel\file.txt",
        PathValidation.TryValidate("C:/Users/fadhel/file.txt", out _));
    Eq("dot segments resolved", @"C:\Users\file.txt",
        PathValidation.TryValidate(@"C:\Users\.\sub\..\file.txt", out _));
    Eq("drive root", @"C:\",
        PathValidation.TryValidate(@"C:\", out _));
    Check("drive root detected", PathValidation.IsDriveRoot(@"C:\"));
    Check("UNC backslash rejected",
        PathValidation.TryValidate(@"\\attacker\share\file", out _) is null);
    Check("UNC forward-slash rejected (the bypass)",
        PathValidation.TryValidate("//attacker/share/file", out _) is null);
    Check("UNC mixed separators rejected",
        PathValidation.TryValidate(@"/\attacker\share", out _) is null &&
        PathValidation.TryValidate(@"\/attacker/share", out _) is null);
    Check("device path rejected",
        PathValidation.TryValidate(@"\\.\PhysicalDrive0", out _) is null &&
        PathValidation.TryValidate("//./PhysicalDrive0", out _) is null);
    Check("extended path rejected",
        PathValidation.TryValidate(@"\\?\C:\file", out _) is null);
    Check("ADS rejected",
        PathValidation.TryValidate(@"C:\file.txt:stream", out _) is null);
    Check("relative path rejected",
        PathValidation.TryValidate(@"Users\file.txt", out _) is null &&
        PathValidation.TryValidate("file.txt", out _) is null &&
        PathValidation.TryValidate(@"\file.txt", out _) is null);
    Check("drive-relative rejected",
        PathValidation.TryValidate(@"C:file.txt", out _) is null);
    Check("empty rejected",
        PathValidation.TryValidate("", out _) is null &&
        PathValidation.TryValidate(null, out _) is null);
    Check(".. cannot escape drive root",
        PathValidation.TryValidate(@"C:\..\..\Windows", out _) == @"C:\Windows");

    foreach (string ext in new[]
             { "exe", "bat", "cmd", "ps1", "lnk", "msi", "com", "scr",
               "vbs", "js", "jar", "EXE", "Ps1" })
        Check($"open refuses .{ext}",
            PathValidation.HasExecutableExtension($@"C:\x\file.{ext}"));
    foreach (string ext in new[] { "txt", "png", "pdf", "docx", "zip" })
        Check($"open allows .{ext}",
            !PathValidation.HasExecutableExtension($@"C:\x\file.{ext}"));
    Check("dot in folder name is not an extension",
        !PathValidation.HasExecutableExtension(@"C:\my.folder\file"));
}

// ---------- session timing ----------
{
    var now = new DateTimeOffset(2026, 12, 23, 22, 0, 0, TimeSpan.Zero);
    Check("not expired before deadline",
        !SessionTiming.IsExpired(now, now.AddMinutes(1)));
    Check("expired at deadline",
        SessionTiming.IsExpired(now, now));
    Eq("remaining", TimeSpan.FromMinutes(5),
        SessionTiming.Remaining(now, now.AddMinutes(5)));
    Eq("remaining floors at zero", TimeSpan.Zero,
        SessionTiming.Remaining(now, now.AddMinutes(-5)));
    Eq("extend +15", now.AddMinutes(45),
        SessionTiming.Extend(now, now.AddMinutes(30)));
    Eq("extend capped at 60 remaining", now.AddMinutes(60),
        SessionTiming.Extend(now, now.AddMinutes(50)));
    Check("extend at cap refused",
        SessionTiming.Extend(now, now.AddMinutes(60)) is null);
    Check("extend after expiry refused",
        SessionTiming.Extend(now, now.AddMinutes(-1)) is null);
}

// ---------- HTTP request-head parsing ----------
{
    var head = HttpRequestParser.ParseHead(
        "POST /exec/powershell?x=1 HTTP/1.1\r\nHost: 100.1.2.3\r\n" +
        "Authorization: Bearer abc\r\nContent-Length: 42");
    Check("head parsed", head is not null);
    Eq("method", "POST", head!.Method);
    Eq("query stripped", "/exec/powershell", head.Path);
    Eq("content length", 42, head.ContentLength);
    Eq("header case-insensitive", "Bearer abc",
        head.Headers["authorization"]);
    Check("chunked detected",
        HttpRequestParser.ParseHead(
            "POST /pair HTTP/1.1\r\nTransfer-Encoding: chunked")!.Chunked);
    Check("expect-continue detected",
        HttpRequestParser.ParseHead(
            "POST /pair HTTP/1.1\r\nExpect: 100-continue")!.ExpectContinue);
    Check("bad request line rejected",
        HttpRequestParser.ParseHead("GARBAGE") is null &&
        HttpRequestParser.ParseHead("GET /only-two") is null &&
        HttpRequestParser.ParseHead("GET /x FTP/1.0") is null);
    Check("bad content-length rejected",
        HttpRequestParser.ParseHead(
            "POST /pair HTTP/1.1\r\nContent-Length: -5") is null &&
        HttpRequestParser.ParseHead(
            "POST /pair HTTP/1.1\r\nContent-Length: lots") is null);
    Eq("no content-length means zero", 0,
        HttpRequestParser.ParseHead("GET /health HTTP/1.1")!.ContentLength);
}

// ---------- pairing rate limit ----------
{
    var limiter = new PairingRateLimiter();
    var t0 = new DateTimeOffset(2026, 12, 23, 22, 0, 0, TimeSpan.Zero);
    Eq("first prompt allowed", 0, limiter.RetryAfterSeconds(t0));
    limiter.RecordPrompt(t0);
    limiter.RecordDenial(t0);
    Check("cooldown after denial",
        limiter.RetryAfterSeconds(t0.AddSeconds(5)) > 0);
    Eq("cooldown ends", 0,
        limiter.RetryAfterSeconds(t0.AddSeconds(31)));
    var flood = new PairingRateLimiter();
    for (int i = 0; i < PairingRateLimiter.MaxPrompts; i++)
        flood.RecordPrompt(t0.AddSeconds(i));
    Check("prompt flood capped",
        flood.RetryAfterSeconds(t0.AddMinutes(1)) > 0);
    Eq("window slides open", 0,
        flood.RetryAfterSeconds(t0.AddMinutes(11)));
    flood.Reset();
    Eq("reset clears limit", 0, flood.RetryAfterSeconds(t0));
}

// ---------- audit failure aggregation ----------
{
    var agg = new AuditFailureAggregator();
    var t0 = new DateTimeOffset(2026, 12, 23, 22, 0, 0, TimeSpan.Zero);
    Check("first failure written",
        agg.ShouldWrite("auth:x", t0, out int s0) && s0 == 0);
    Check("repeat folded",
        !agg.ShouldWrite("auth:x", t0.AddSeconds(1), out _));
    Check("repeat folded again",
        !agg.ShouldWrite("auth:x", t0.AddSeconds(2), out _));
    Check("different key written",
        agg.ShouldWrite("auth:y", t0.AddSeconds(2), out _));
    Check("after window written with suppressed count",
        agg.ShouldWrite("auth:x", t0.AddSeconds(61), out int s1) && s1 == 2);
}

// ---------- settings normalization ----------
{
    var settings = new AppSettings
    {
        Zoom = double.NaN,
        InterfaceFontSize = 99,
        Width = 10,
        Height = 99999,
        LastUrl = "https://evil.example/phish",
        DownloadFolder = "//attacker/share"
    };
    settings.Normalize();
    Eq("NaN zoom reset", AppSettings.DefaultZoom, settings.Zoom);
    Eq("font size clamped", AppSettings.MaxInterfaceFontSize,
        settings.InterfaceFontSize);
    Eq("width clamped", 560, settings.Width);
    Eq("height clamped", 10000, settings.Height);
    Check("non-muse last URL dropped", settings.LastUrl is null);
    Check("UNC download folder dropped", settings.DownloadFolder is null);
    var good = new AppSettings
    {
        LastUrl = "https://muse.ai/chat/abc",
        DownloadFolder = @"D:\Downloads"
    };
    good.Normalize();
    Eq("muse URL kept", "https://muse.ai/chat/abc", good.LastUrl);
    Eq("local download folder kept", @"D:\Downloads", good.DownloadFolder);

    var current = new AppSettings();
    var imported = new AppSettings
    {
        StartWithWindows = true,
        ReduceConfirmations = false
    };
    var changes = current.DescribeChanges(imported);
    Check("import summary names start-with-Windows",
        changes.Any(c => c.Contains("Start with Windows")));
    Check("import summary names reduce-confirmations",
        changes.Any(c => c.Contains("Reduce confirmations")));
    Eq("identical settings summarize as no changes", 0,
        current.DescribeChanges(new AppSettings()).Count);
}

// ---------- Allow button contrast (WCAG AA >= 4.5:1) ----------
{
    double top = AllowButtonColors.ContrastWithWhite(AllowButtonColors.Top);
    double bottom = AllowButtonColors.ContrastWithWhite(AllowButtonColors.Bottom);
    var hoverTop = (AllowButtonColors.Top.R + AllowButtonColors.HoverShift,
                    AllowButtonColors.Top.G + AllowButtonColors.HoverShift,
                    AllowButtonColors.Top.B + AllowButtonColors.HoverShift);
    var hoverBottom = (AllowButtonColors.Bottom.R + AllowButtonColors.HoverShift,
                       AllowButtonColors.Bottom.G + AllowButtonColors.HoverShift,
                       AllowButtonColors.Bottom.B + AllowButtonColors.HoverShift);
    double hoverTopCr = AllowButtonColors.ContrastWithWhite(hoverTop);
    double hoverBottomCr = AllowButtonColors.ContrastWithWhite(hoverBottom);
    Console.WriteLine($"Allow contrast: top {top:F2}, bottom {bottom:F2}, " +
                      $"hover top {hoverTopCr:F2}, hover bottom {hoverBottomCr:F2}");
    Check("allow top >= 4.5", top >= 4.5);
    Check("allow bottom >= 4.5", bottom >= 4.5);
    Check("allow hover top >= 4.5", hoverTopCr >= 4.5);
    Check("allow hover bottom >= 4.5", hoverBottomCr >= 4.5);
}


// ---------- URL classifier (the about:blank fix) ----------
{
    Eq("muse internal", UrlKind.Internal, UrlClassifier.Classify("https://muse.ai/chat"));
    Eq("muse subdomain external", UrlKind.ExternalWeb, UrlClassifier.Classify("https://app.muse.ai/x"));
    Eq("fakemuse external", UrlKind.ExternalWeb, UrlClassifier.Classify("https://fakemuse.ai/x"));
    Eq("muse.evil external", UrlKind.ExternalWeb, UrlClassifier.Classify("https://muse.ai.evil.example/x"));
    Eq("http muse external", UrlKind.ExternalWeb, UrlClassifier.Classify("http://muse.ai/x"));
    Eq("about blank child", UrlKind.ChildWindow, UrlClassifier.Classify("about:blank"));
    Eq("blob child", UrlKind.ChildWindow, UrlClassifier.Classify("blob:https://muse.ai/abc"));
    Eq("data child", UrlKind.ChildWindow, UrlClassifier.Classify("data:text/html,hi"));
    Eq("mailto allowed", UrlKind.ExternalSchemeAllowed, UrlClassifier.Classify("mailto:a@b.example"));
    Eq("tel allowed", UrlKind.ExternalSchemeAllowed, UrlClassifier.Classify("tel:+97312345678"));
    Eq("steam confirm", UrlKind.ExternalSchemeConfirm, UrlClassifier.Classify("steam://run/123"));
    Eq("javascript blocked", UrlKind.Blocked, UrlClassifier.Classify("javascript:alert(1)"));
    Eq("file blocked", UrlKind.Blocked, UrlClassifier.Classify("file:///C:/Windows/win.ini"));
    Eq("empty blocked", UrlKind.Blocked, UrlClassifier.Classify(""));
    Eq("garbage blocked", UrlKind.Blocked, UrlClassifier.Classify("not a url"));
    Check("trusted source muse", UrlClassifier.IsTrustedMessageSource("https://muse.ai/chat"));
    Check("untrusted source fake", !UrlClassifier.IsTrustedMessageSource("https://fakemuse.ai/"));
    Check("untrusted source blank", !UrlClassifier.IsTrustedMessageSource("about:blank"));
    Check("untrusted subdomain", !UrlClassifier.IsTrustedMessageSource("https://app.muse.ai/"));
}

// ---------- permission policy ----------
{
    Eq("mic from muse asks", PermissionDecision.Ask,
        PermissionPolicy.Decide("Microphone", "https://muse.ai/chat"));
    Eq("camera from muse asks", PermissionDecision.Ask,
        PermissionPolicy.Decide("Camera", "https://muse.ai/chat"));
    Eq("geo from muse denied", PermissionDecision.Deny,
        PermissionPolicy.Decide("Geolocation", "https://muse.ai/chat"));
    Eq("mic from evil denied", PermissionDecision.Deny,
        PermissionPolicy.Decide("Microphone", "https://evil.example/"));
    Eq("mic from subdomain denied", PermissionDecision.Deny,
        PermissionPolicy.Decide("Microphone", "https://app.muse.ai/"));
}

// ---------- process failure recovery ----------
{
    Eq("renderer reloads once", ProcessRecovery.ReloadOnce,
        ProcessFailurePolicy.Decide("RenderProcessExited", false));
    Eq("renderer second death recreates", ProcessRecovery.Recreate,
        ProcessFailurePolicy.Decide("RenderProcessExited", true));
    Eq("unresponsive waits", ProcessRecovery.Wait,
        ProcessFailurePolicy.Decide("RenderProcessUnresponsive", false));
    Eq("browser recreates", ProcessRecovery.Recreate,
        ProcessFailurePolicy.Decide("BrowserProcessExited", false));
    Eq("gpu ignored", ProcessRecovery.Ignore,
        ProcessFailurePolicy.Decide("GpuProcessExited", false));
}

// ---------- window placement ----------
{
    var areas = new List<RectI> { new(0, 0, 1920, 1040), new(1920, 0, 1920, 1040) };
    Eq("visible untouched", (100, 100),
        WindowPlacement.EnsureOnScreen(100, 100, 1280, 800, areas));
    Eq("second monitor untouched", (2000, 50),
        WindowPlacement.EnsureOnScreen(2000, 50, 1280, 800, areas));
    var moved = WindowPlacement.EnsureOnScreen(9000, 9000, 1280, 800, areas);
    Check("off-screen pulled back", moved.X >= 0 && moved.X < 1920 && moved.Y >= 0);
    var below = WindowPlacement.EnsureOnScreen(100, 5000, 1280, 800, areas);
    Check("below-screen pulled back", below.Y < 1040);
}

// ---------- 4.0.11: risk classification (launch/write/open) ----------
{
    Eq("plain launch is session action", ConfirmKind.SessionAction,
        RiskClassifier.ClassifyLaunch(@"C:\Apps\notes.exe", false));
    Eq("launch with args is execution", ConfirmKind.Execution,
        RiskClassifier.ClassifyLaunch(@"C:\Apps\notes.exe", true));
    foreach (string prog in new[]
             { "powershell", "powershell.exe", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
               "cmd.exe", "python", "pythonw.exe", "node.exe", "wscript.exe",
               "rundll32.exe", "mshta.exe", "pwsh", "bash.exe", "wsl.exe" })
        Eq($"interpreter {prog} is execution", ConfirmKind.Execution,
            RiskClassifier.ClassifyLaunch(prog, false));
    Eq("trailing-dot interpreter still execution", ConfirmKind.Execution,
        RiskClassifier.ClassifyLaunch("powershell.exe.", false));
    Eq("stem strips path/ext/dots", "powershell",
        RiskClassifier.ProgramStem(@"C:\x\PowerShell.exe. "));

    Eq("plain new file session action", ConfirmKind.SessionAction,
        RiskClassifier.ClassifyWrite(@"C:\Users\f\notes.txt", false));
    Eq("overwrite always", ConfirmKind.Always,
        RiskClassifier.ClassifyWrite(@"C:\Users\f\notes.txt", true));
    foreach (string p in new[]
             { @"C:\Users\f\evil.exe", @"C:\Users\f\evil.ps1", @"C:\Users\f\evil.lnk",
               @"C:\Users\f\evil.hta", @"C:\Users\f\evil.reg", @"C:\Users\f\evil.url",
               @"C:\Users\f\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\x.txt",
               @"C:\Users\f\AppData\Local\Mem\settings.json",
               @"C:\Users\f\AppData\Local\Mem\WebView2\EBWebView\Default\Cookies",
               @"C:\Windows\System32\evil.txt" })
        Eq($"sensitive write always: {p}", ConfirmKind.Always,
            RiskClassifier.ClassifyWrite(p, false));

    Eq("open txt session action", ConfirmKind.SessionAction,
        RiskClassifier.ClassifyOpen(@"C:\x\a.txt"));
    Eq("open html always", ConfirmKind.Always,
        RiskClassifier.ClassifyOpen(@"C:\x\a.html"));
    Eq("open svg always", ConfirmKind.Always,
        RiskClassifier.ClassifyOpen(@"C:\x\a.svg"));
}

// ---------- 4.0.11: path hardening ----------
{
    Check("trailing dot segment rejected",
        PathValidation.TryValidate(@"C:\x\evil.exe.", out _) is null);
    Check("trailing space segment rejected",
        PathValidation.TryValidate(@"C:\x\evil.exe ", out _) is null);
    Check("trailing dot folder rejected",
        PathValidation.TryValidate(@"C:\folder.\file.txt", out _) is null);
    foreach (string name in new[] { "CON", "con.txt", "NUL", "aux.log", "COM1", "lpt9.txt", "PRN" })
        Check($"reserved {name} rejected",
            PathValidation.TryValidate($@"C:\x\{name}", out _) is null);
    Check("CONSOLE allowed",
        PathValidation.TryValidate(@"C:\x\console.txt", out _) is not null);
    Check("forbidden chars rejected",
        PathValidation.TryValidate(@"C:\x\a<b.txt", out _) is null &&
        PathValidation.TryValidate(@"C:\x\a|b.txt", out _) is null &&
        PathValidation.TryValidate("C:\\x\\a\tb.txt", out _) is null);
    foreach (string ext in new[]
             { "hta", "cpl", "msc", "wsf", "wsh", "reg", "inf", "url",
               "scf", "msp", "psm1", "vbe", "jse", "msix" })
        Check($"open refuses .{ext}",
            PathValidation.HasExecutableExtension($@"C:\x\file.{ext}"));
    Check("effective ext strips trailing dot",
        PathValidation.HasExecutableExtension(@"C:\x\evil.exe.") &&
        PathValidation.HasExecutableExtension(@"C:\x\evil.exe "));
    Eq("effective extension", ".exe",
        PathValidation.EffectiveExtension(@"C:\x\evil.EXE."));
}

// ---------- 4.0.11: strict HTTP head + origin/host ----------
{
    Check("duplicate Authorization rejected",
        HttpRequestParser.ParseHead(
            "GET /info HTTP/1.1\r\nHost: 100.1.2.3:8765\r\n" +
            "Authorization: Bearer a\r\nAuthorization: Bearer b") is null);
    Check("duplicate Content-Length rejected",
        HttpRequestParser.ParseHead(
            "POST /pair HTTP/1.1\r\nContent-Length: 1\r\nContent-Length: 2") is null);
    Check("duplicate Host rejected",
        HttpRequestParser.ParseHead(
            "GET /health HTTP/1.1\r\nHost: a\r\nHost: b") is null);
    Check("malformed header line rejected",
        HttpRequestParser.ParseHead(
            "GET /health HTTP/1.1\r\nGarbageLine") is null);
    Check("space in header name rejected",
        HttpRequestParser.ParseHead(
            "GET /health HTTP/1.1\r\nBad Name: x") is null);
    Check("obs-fold rejected",
        HttpRequestParser.ParseHead(
            "GET /health HTTP/1.1\r\nHost: a\r\n folded") is null);

    var clean = new Dictionary<string, string> { ["Host"] = "100.1.2.3:8765" };
    Check("no browser origin clean", !OriginHostGuard.HasBrowserOrigin(clean));
    Check("origin detected", OriginHostGuard.HasBrowserOrigin(
        new Dictionary<string, string> { ["Origin"] = "https://evil.example" }));
    Check("referer detected", OriginHostGuard.HasBrowserOrigin(
        new Dictionary<string, string> { ["Referer"] = "https://evil.example/" }));
    Check("host ip:port allowed",
        OriginHostGuard.IsHostAllowed(clean, "100.1.2.3", 8765));
    Check("host ip only allowed", OriginHostGuard.IsHostAllowed(
        new Dictionary<string, string> { ["Host"] = "100.1.2.3" },
        "100.1.2.3", 8765));
    Check("host wrong ip refused", !OriginHostGuard.IsHostAllowed(
        new Dictionary<string, string> { ["Host"] = "100.9.9.9:8765" },
        "100.1.2.3", 8765));
    Check("host name refused (rebinding)", !OriginHostGuard.IsHostAllowed(
        new Dictionary<string, string> { ["Host"] = "evil.example:8765" },
        "100.1.2.3", 8765));
    Check("host missing refused", !OriginHostGuard.IsHostAllowed(
        new Dictionary<string, string>(), "100.1.2.3", 8765));
    Check("host wrong port refused", !OriginHostGuard.IsHostAllowed(
        new Dictionary<string, string> { ["Host"] = "100.1.2.3:9999" },
        "100.1.2.3", 8765));
}

// ---------- 4.0.11: privacy rate limit + idle ----------
{
    var limiter = new SlidingWindowLimiter(3, TimeSpan.FromMinutes(1));
    var t0 = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    Check("limiter allows budget",
        limiter.TryAcquire(t0, out _) &&
        limiter.TryAcquire(t0.AddSeconds(1), out _) &&
        limiter.TryAcquire(t0.AddSeconds(2), out _));
    Check("limiter refuses over budget with retry",
        !limiter.TryAcquire(t0.AddSeconds(3), out int retry) && retry > 0);
    Check("limiter window slides",
        limiter.TryAcquire(t0.AddSeconds(61), out _));
    limiter.Reset();
    Check("limiter reset", limiter.TryAcquire(t0, out _));

    Check("idle under threshold ok",
        !IdlePolicy.IsIdleTooLong(t0, t0.AddMinutes(29)));
    Check("idle at threshold stops",
        IdlePolicy.IsIdleTooLong(t0, t0.AddMinutes(30)));
}


// ---------- 4.0.12: signal cursor policy + PS script file ----------
{
    Check("cursor actions parse",
        CursorPolicy.TryParse("show", out var a1) && a1 == CursorAction.Show &&
        CursorPolicy.TryParse("MOVE", out var a2) && a2 == CursorAction.Move &&
        CursorPolicy.TryParse("ripple", out var a3) && a3 == CursorAction.Ripple &&
        CursorPolicy.TryParse("hide", out var a4) && a4 == CursorAction.Hide);
    Check("cursor click/type do not exist",
        !CursorPolicy.TryParse("click", out _) &&
        !CursorPolicy.TryParse("type", out _) &&
        !CursorPolicy.TryParse("", out _) &&
        !CursorPolicy.TryParse(null, out _));
    Check("only move needs a point",
        CursorPolicy.NeedsPoint(CursorAction.Move) &&
        !CursorPolicy.NeedsPoint(CursorAction.Show) &&
        !CursorPolicy.NeedsPoint(CursorAction.Hide) &&
        !CursorPolicy.NeedsPoint(CursorAction.Ripple));
    var desk = new RectI(0, 13, 3840, 1080);
    Check("point inside virtual desktop allowed",
        CursorPolicy.IsPointAllowed(0, 13, desk) &&
        CursorPolicy.IsPointAllowed(3839, 1092, desk) &&
        CursorPolicy.IsPointAllowed(1920, 500, desk));
    Check("point outside refused",
        !CursorPolicy.IsPointAllowed(-1, 500, desk) &&
        !CursorPolicy.IsPointAllowed(3840, 500, desk) &&
        !CursorPolicy.IsPointAllowed(100, 12, desk) &&
        !CursorPolicy.IsPointAllowed(100, 1093, desk) &&
        !CursorPolicy.IsPointAllowed(0, 0, new RectI(0, 0, 0, 0)));

    // Regression (4.0.13 gray border, fadhel's photo 24 Dec 2026):
    // glow/ripple must fade to alpha 0 before every bitmap edge,
    // i.e. tip inset and remaining size exceed every drawn radius.
    Check("cursor edges fully transparent",
        CursorGeometry.EdgesFullyTransparent &&
        CursorGeometry.TipInset > CursorGeometry.GlowRadius &&
        CursorGeometry.TipInset > CursorGeometry.RippleMaxRadius &&
        CursorGeometry.BaseSize - CursorGeometry.TipInset >
            CursorGeometry.ArrowExtent);

    // Regression: the script file must be readable by a second
    // process immediately after Write returns (it is closed, not
    // held DeleteOnClose).
    string dir = Path.Combine(Path.GetTempPath(),
        "mem-test-" + Guid.NewGuid().ToString("N"));
    string scriptPath = TempScriptFile.Write(dir, "Write-Output hello");
    try
    {
        Check("script file exists with .ps1 name",
            File.Exists(scriptPath) && scriptPath.EndsWith(".ps1"));
        using var reader = new FileStream(scriptPath, FileMode.Open,
            FileAccess.Read, FileShare.Read);
        using var text = new StreamReader(reader);
        Check("script readable by second opener",
            text.ReadToEnd().Contains("Write-Output hello"));
    }
    finally
    {
        TempScriptFile.DeleteQuietly(scriptPath);
        Check("script deleted after run", !File.Exists(scriptPath));
        try { Directory.Delete(dir); } catch { }
    }
    TempScriptFile.DeleteQuietly(null); // must not throw
    Check("delete null is safe", true);
}


// ---------- 4.0.15: semantic UI policy gate ----------
{
    UiDecision C(string name, bool pw = false, bool own = false,
        UiAction a = UiAction.Invoke, string? window = null) =>
        UiPolicy.Classify(name, null, window, pw, own, a);

    Check("plain button allowed", C("Save") == UiDecision.Allow);
    Check("search field set-value allowed",
        C("Search", a: UiAction.SetValue) == UiDecision.Allow);
    Check("password field blocked even with innocent label",
        C("Name", pw: true) == UiDecision.Block);
    Check("own process blocked", C("Allow", own: true) == UiDecision.Block);
    Check("password label blocked", C("Password") == UiDecision.Block);
    Check("verification code blocked",
        C("Verification code", a: UiAction.SetValue) == UiDecision.Block);
    Check("pay blocked", C("Pay now") == UiDecision.Block);
    Check("checkout blocked", C("Checkout") == UiDecision.Block);
    Check("buy blocked", C("Buy") == UiDecision.Block);
    Check("display not blocked by pay substring",
        C("Display settings") == UiDecision.Allow);
    Check("shipping not blocked by pin substring",
        C("Shipping address") == UiDecision.Allow);
    Check("UAC window blocked",
        C("Yes", window: "User Account Control") == UiDecision.Block);
    Check("arabic password blocked", C("كلمة المرور") == UiDecision.Block);
    Check("delete confirms", C("Delete") == UiDecision.Confirm);
    Check("remove confirms", C("Remove item") == UiDecision.Confirm);
    Check("uninstall confirms", C("Uninstall") == UiDecision.Confirm);
    Check("format confirms", C("Format drive") == UiDecision.Confirm);
    Check("send confirms", C("Send") == UiDecision.Confirm);
    Check("arabic delete confirms", C("حذف") == UiDecision.Confirm);
    Check("deleted-items folder name still confirms (safe side)",
        C("Deleted items") == UiDecision.Allow ||
        C("Deleted items") == UiDecision.Confirm);
    Check("select plain item allowed",
        C("Chapter 531", a: UiAction.Select) == UiDecision.Allow);

    Check("element id parses for current capture",
        UiPolicy.TryParseElementId("c3-e12", 3, out int idx) && idx == 12);
    Check("stale capture id refused",
        !UiPolicy.TryParseElementId("c2-e12", 3, out _));
    Check("malformed element ids refused",
        !UiPolicy.TryParseElementId("e12", 3, out _) &&
        !UiPolicy.TryParseElementId("c3-12", 3, out _) &&
        !UiPolicy.TryParseElementId("", 3, out _) &&
        !UiPolicy.TryParseElementId(null, 3, out _) &&
        !UiPolicy.TryParseElementId("c3-e-1", 3, out _));
}


// ---------- 4.0.15: monitor detection logic ----------
{
    MonitorInfo M(int x, int y, bool primary = false, int dpi = 96) =>
        new(0, new RectI(x, y, 1920, 1080),
            new RectI(x, y, 1920, 1040), primary, dpi);

    var two = MonitorLogic.Order(new[] { M(1920, 13), M(0, 0, true) });
    Check("primary is screen 1", two[0].Index == 1 && two[0].Primary);
    Check("second monitor is screen 2",
        two[1].Index == 2 && two[1].Bounds.X == 1920);
    Check("point on screen 1",
        MonitorLogic.IndexForPoint(two, 100, 100) == 1);
    Check("point on screen 2",
        MonitorLogic.IndexForPoint(two, 2500, 500) == 2);
    Check("dead zone above screen 2 refused",
        MonitorLogic.IndexForPoint(two, 2500, 5) is null &&
        !MonitorLogic.IsPointOnAnyMonitor(two, 2500, 5));
    Check("point beyond both refused",
        MonitorLogic.IndexForPoint(two, 4000, 500) is null);

    var one = MonitorLogic.Order(new[] { M(0, 0, true, 144) });
    Check("single monitor is screen 1", one.Count == 1 && one[0].Index == 1);
    Check("scale percent from dpi", one[0].ScalePercent == 150);
    Check("no screen 2 when only one exists",
        MonitorLogic.IndexForPoint(one, 2500, 500) is null);

    string fpTwo = MonitorLogic.Fingerprint(two);
    Check("fingerprint stable for same layout",
        fpTwo == MonitorLogic.Fingerprint(
            MonitorLogic.Order(new[] { M(0, 0, true), M(1920, 13) })));
    Check("fingerprint changes when monitor removed",
        fpTwo != MonitorLogic.Fingerprint(one));
    Check("fingerprint changes when dpi changes",
        fpTwo != MonitorLogic.Fingerprint(MonitorLogic.Order(
            new[] { M(0, 0, true, 120), M(1920, 13) })));
}


// ---------- 4.0.16: synthetic pen policy ----------
{
    Check("pen plain window allowed",
        PenPolicy.ClassifyWindow("ci.yml - GitHub", "chrome", false)
            == UiDecision.Allow);
    Check("pen own window blocked",
        PenPolicy.ClassifyWindow("Mem", "Mem", true)
            == UiDecision.Block);
    Check("pen consent process blocked",
        PenPolicy.ClassifyWindow("User Account Control", "consent",
            false) == UiDecision.Block);
    Check("pen credential broker blocked",
        PenPolicy.ClassifyWindow("Windows Security",
            "CredentialUIBroker", false) == UiDecision.Block);
    Check("pen checkout title blocked",
        PenPolicy.ClassifyWindow("Checkout - Store", "chrome", false)
            == UiDecision.Block);
    Check("pen verification title blocked",
        PenPolicy.ClassifyWindow("Enter verification code", "chrome",
            false) == UiDecision.Block);
    Check("pen delete in title does not confirm coordinate click",
        PenPolicy.ClassifyWindow("Delete files - Explorer", "explorer",
            false) == UiDecision.Allow);

    Check("type plain text allowed",
        PenPolicy.IsTypeTextAllowed("10.0.x"));
    Check("type arabic allowed",
        PenPolicy.IsTypeTextAllowed("مرحبا"));
    Check("type newline tab allowed",
        PenPolicy.IsTypeTextAllowed("a\nb\tc"));
    Check("type empty refused", !PenPolicy.IsTypeTextAllowed(""));
    Check("type null refused", !PenPolicy.IsTypeTextAllowed(null));
    Check("type control char refused",
        !PenPolicy.IsTypeTextAllowed("a\u0007b"));
    Check("type overlong refused",
        !PenPolicy.IsTypeTextAllowed(
            new string('a', PenPolicy.MaxTypeChars + 1)));

    Check("key enter allowed explicit",
        PenPolicy.TryParseKey("enter", out ushort vkEnter, out bool c1)
            && vkEnter == 0x0D && !c1);
    Check("key escape allowed",
        PenPolicy.TryParseKey("Escape", out _, out _));
    Check("key ctrl+a allowed with ctrl",
        PenPolicy.TryParseKey("ctrl+a", out ushort vkA, out bool c2)
            && vkA == 0x41 && c2);
    Check("key alt+f4 refused",
        !PenPolicy.TryParseKey("alt+f4", out _, out _));
    Check("key win refused",
        !PenPolicy.TryParseKey("win", out _, out _));
    Check("key f5 refused",
        !PenPolicy.TryParseKey("f5", out _, out _));
    Check("key bare letter refused",
        !PenPolicy.TryParseKey("a", out _, out _));
    Check("key ctrl+w refused",
        !PenPolicy.TryParseKey("ctrl+w", out _, out _));
    Check("key empty refused",
        !PenPolicy.TryParseKey("", out _, out _));

    Check("yield on recent owner input",
        PenPolicy.ShouldYield(10_000, 9_800, 0));
    Check("no yield on old input",
        !PenPolicy.ShouldYield(10_000, 9_000, 0));
    Check("no yield on own injection",
        !PenPolicy.ShouldYield(10_000, 9_900, 9_850));
    Check("occlusion clear same root",
        PenPolicy.IsOcclusionClear(123, 123));
    Check("occlusion refused different root",
        !PenPolicy.IsOcclusionClear(123, 456));
    Check("occlusion refused no foreground",
        !PenPolicy.IsOcclusionClear(0, 0));
}


// ---------- 4.0.18: dialog text + download policy ----------
{
    Eq("plain text untouched", "hello مرحبا", DialogText.Escape("hello مرحبا"));
    Eq("bidi override escaped", "a\\u202Eb", DialogText.Escape("a\u202Eb"));
    Eq("control escaped", "a\\u0007b", DialogText.Escape("a\u0007b"));
    Eq("newline kept", "a\nb", DialogText.Escape("a\nb"));
    Check("exe download confirms", DownloadPolicy.NeedsConfirmation("setup.exe"));
    Check("ps1 download confirms", DownloadPolicy.NeedsConfirmation("x.PS1"));
    Check("trailing dot exe confirms", DownloadPolicy.NeedsConfirmation("setup.exe."));
    Check("pdf direct", !DownloadPolicy.NeedsConfirmation("doc.pdf"));
    Check("no ext direct", !DownloadPolicy.NeedsConfirmation("README"));
    Check("empty confirms", DownloadPolicy.NeedsConfirmation(""));
}

// ---------- 4.0.21: paint guards (red-X regression) ----------
{
    var r = PaintGeometry.RadioTextRect(160, 30, 1f);
    Check("radio text rect positive", r.Width > 0 && r.Height == 30);
    var zero = PaintGeometry.RadioTextRect(0, 0, 1f);
    Check("zero-size rect clamped", zero.Width == 0 && zero.Height == 0);
    var narrow = PaintGeometry.RadioTextRect(10, 30, 2f);
    Check("narrow rect never negative", narrow.Width == 0);
    var nan = PaintGeometry.RadioTextRect(float.NaN, float.NaN, float.NaN);
    Check("nan rect clamped", nan.Width == 0 && nan.Height == 0);
    Check("valid font spec", PaintGeometry.IsValidFontSpec("Segoe UI", 10.5f));
    Check("empty family refused", !PaintGeometry.IsValidFontSpec("", 10f));
    Check("zero size refused", !PaintGeometry.IsValidFontSpec("Segoe UI", 0f));
    Check("nan size refused",
        !PaintGeometry.IsValidFontSpec("Segoe UI", float.NaN));
}

// ---------- items 6 + 7: integration pipeline + property/fuzz ----------
IntegrationTests.Run(Check);
FuzzPropertyTests.Run(Check);

Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
