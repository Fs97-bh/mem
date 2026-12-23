using Mem;

// Minimal test runner: each Check is one assertion; any failure
// prints FAIL and makes the process exit non-zero.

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
    Eq("plain path", @"C:\Users\user\file.txt",
        PathValidation.TryValidate(@"C:\Users\user\file.txt", out _));
    Eq("forward slashes normalized", @"C:\Users\user\file.txt",
        PathValidation.TryValidate("C:/Users/user/file.txt", out _));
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

Console.WriteLine($"\n{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
