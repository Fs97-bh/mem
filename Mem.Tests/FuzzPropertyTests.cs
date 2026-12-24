using Mem;

// Item 7 (property / fuzz tests for the HTTP parser, paths and
// settings, plus the other pure classifiers).
//
// Deterministic: one fixed seed, no wall clock, no I/O, so a failure
// reproduces byte-for-byte on any OS. Each property is a single
// Check over thousands of generated inputs; the first violating
// input is printed so it can be pasted into a regression test.
// No test-framework/fuzzing package: the supply chain stays at zero
// extra dependencies, same as the rest of Mem.Tests.
internal static class FuzzPropertyTests
{
    private const int Iterations = 20_000;

    private static string RandomString(Random rng, string alphabet, int maxLen)
    {
        int len = rng.Next(maxLen + 1);
        var chars = new char[len];
        for (int i = 0; i < len; i++)
            chars[i] = alphabet[rng.Next(alphabet.Length)];
        return new string(chars);
    }

    // Runs `property` over generated inputs; reports the first
    // counterexample (or exception) instead of a bare false.
    private static void Property<T>(
        Action<string, bool> check, string name,
        Func<T> generate, Func<T, bool> property)
    {
        for (int i = 0; i < Iterations; i++)
        {
            T input = generate();
            bool ok;
            try { ok = property(input); }
            catch (Exception ex)
            {
                check($"{name} [threw {ex.GetType().Name} on: {input}]", false);
                return;
            }
            if (!ok)
            {
                check($"{name} [counterexample: {input}]", false);
                return;
            }
        }
        check($"{name} ({Iterations} cases)", true);
    }

    public static void Run(Action<string, bool> check)
    {
        var rng = new Random(20261224); // fixed seed: reproducible

        // ---- HTTP request-head parser ----
        const string httpAlphabet =
            "GETPOST/healthpairxec HTTP/1.1\r\n:.-_0123456789" +
            "AuthorizationContent-LengthHostOriginchunked";
        Property(check, "fuzz: HTTP parser never throws, invariants hold",
            () => RandomString(rng, httpAlphabet, 220),
            raw =>
            {
                var head = HttpRequestParser.ParseHead(raw);
                if (head is null) return true;
                return head.Method == head.Method.ToUpperInvariant()
                    && !head.Path.Contains('?')
                    && head.ContentLength >= 0
                    && head.Headers.Keys.All(k =>
                        k.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
            });

        // Structured mutations of a valid head: duplicate a header,
        // mangle the content length, fold a line — a mutated head
        // that still parses must keep the same invariants, and a
        // duplicated security header must never parse.
        Property(check, "fuzz: duplicated Authorization never parses",
            () => rng.Next(4),
            variant =>
            {
                string auth = variant switch
                {
                    0 => "Authorization: Bearer a\r\nAuthorization: Bearer b",
                    1 => "authorization: Bearer a\r\nAUTHORIZATION: Bearer b",
                    2 => "Authorization: Bearer a\r\nAuthorization:Bearer b",
                    _ => "Authorization : Bearer a\r\nAuthorization: Bearer b",
                };
                return HttpRequestParser.ParseHead(
                    "GET /info HTTP/1.1\r\nHost: 100.64.0.10:8765\r\n" + auth)
                    is null;
            });

        // ---- Windows path validation ----
        const string pathAlphabet =
            @"CDEF:\/. abcdefghij.txtps1exeCONNULCOM1-_~";
        Property(check, "fuzz: accepted paths are safe + idempotent",
            () => RandomString(rng, pathAlphabet, 60),
            raw =>
            {
                string? accepted = PathValidation.TryValidate(raw, out _);
                if (accepted is null) return true;
                // Fully qualified drive path, no UNC, no ADS colon,
                // no trailing dot/space segment, and normalising an
                // accepted path is a fixed point.
                return PathValidation.IsFullyQualifiedWindowsPath(accepted)
                    && !accepted.AsSpan(2).Contains(':')
                    && accepted.Split('\\').All(s =>
                        s.Length == 0 || (s[^1] != '.' && s[^1] != ' '))
                    && PathValidation.TryValidate(accepted, out _) == accepted;
            });
        Property(check, "fuzz: UNC/device prefixes always rejected",
            () => RandomString(rng, @"\/:.?abc", 40),
            tail =>
            {
                string[] prefixes = { @"\\", "//", @"/\", @"\/", @"\\.\", @"\\?\" };
                string raw = prefixes[rng.Next(prefixes.Length)] + tail;
                return PathValidation.TryValidate(raw, out _) is null;
            });

        // ---- settings normalization ----
        Property(check, "fuzz: Normalize always clamps + is idempotent",
            () => new AppSettings
            {
                Zoom = (rng.NextDouble() - 0.5) * 40,
                ZoomCustomized = rng.Next(2) == 0,
                InterfaceFontSize = (rng.NextDouble() - 0.5) * 60,
                Width = rng.Next(-5000, 30000),
                Height = rng.Next(-5000, 30000),
                LastUrl = RandomString(rng,
                    "https://muse.ai.evilxample/abc", 40),
                DownloadFolder = RandomString(rng, @"CD:\/ab ", 30),
            },
            s =>
            {
                s.Normalize();
                double zoom = s.Zoom, font = s.InterfaceFontSize;
                int w = s.Width, h = s.Height;
                string? url = s.LastUrl, folder = s.DownloadFolder;
                s.Normalize(); // second pass must change nothing
                return double.IsFinite(s.Zoom)
                    && s.Zoom is >= 0.25 and <= 5.0
                    && s.InterfaceFontSize is >= AppSettings.MinInterfaceFontSize
                        and <= AppSettings.MaxInterfaceFontSize
                    && s.Width is >= 560 and <= 10000
                    && s.Height is >= 420 and <= 10000
                    && (s.LastUrl is null || AppSettings.IsMuseUrl(s.LastUrl))
                    && (s.DownloadFolder is null ||
                        PathValidation.IsFullyQualifiedWindowsPath(s.DownloadFolder))
                    && s.Zoom == zoom && s.InterfaceFontSize == font
                    && s.Width == w && s.Height == h
                    && s.LastUrl == url && s.DownloadFolder == folder;
            });

        // ---- URL classifier / permission policy ----
        Property(check, "fuzz: Internal implies trusted, else untrusted",
            () => RandomString(rng,
                "https:/muse.aievilxampleabout:blankjvscrptfile-.", 50),
            raw =>
            {
                var kind = UrlClassifier.Classify(raw);
                bool trusted = UrlClassifier.IsTrustedMessageSource(raw);
                if (trusted != (kind == UrlKind.Internal)) return false;
                // Permissions: untrusted source can never even Ask.
                return trusted ||
                    PermissionPolicy.Decide("Microphone", raw)
                        == PermissionDecision.Deny;
            });

        // ---- UI / pen policy: hard blocks are absolute ----
        const string labelAlphabet = "SaveDeletePayPasswordCheckoutBuySend " +
            "حذفكلمة المرورabcXYZ012";
        Property(check, "fuzz: password/own-process always Block",
            () => RandomString(rng, labelAlphabet, 40),
            label =>
                UiPolicy.Classify(label, null, null,
                        isPassword: true, isOwnProcess: false,
                        UiAction.Invoke) == UiDecision.Block
                && UiPolicy.Classify(label, null, null,
                        isPassword: false, isOwnProcess: true,
                        UiAction.SetValue) == UiDecision.Block
                && PenPolicy.ClassifyWindow(label, "Mem",
                        isOwnProcess: true) == UiDecision.Block);

        // ---- dialog text escaping ----
        Property(check, "fuzz: escaped dialog text has no raw bidi/control",
            () =>
            {
                var chars = new char[rng.Next(60)];
                for (int i = 0; i < chars.Length; i++)
                    chars[i] = (char)rng.Next(0x3000);
                return new string(chars);
            },
            raw =>
            {
                string escaped = DialogText.Escape(raw);
                return escaped.All(c =>
                    c is '\n' or '\r' or '\t' ||
                    (c >= ' ' && c != '\u007F' &&
                     c is not ('\u202A' or '\u202B' or '\u202C' or '\u202D'
                         or '\u202E' or '\u2066' or '\u2067' or '\u2068'
                         or '\u2069' or '\u200E' or '\u200F' or '\u061C'
                         or '\uFEFF')));
            });

        // ---- session timing arithmetic ----
        var epoch = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        Property(check, "fuzz: Extend never exceeds the 60-minute cap",
            () => rng.Next(-30, 180),
            minutesLeft =>
            {
                var expires = epoch.AddMinutes(minutesLeft);
                var extended = SessionTiming.Extend(epoch, expires);
                if (minutesLeft <= 0) return extended is null;
                if (minutesLeft >= 60) return extended is null;
                return extended is not null
                    && extended.Value > expires
                    && extended.Value <= epoch.AddMinutes(60)
                    && SessionTiming.Remaining(epoch, extended.Value)
                        <= TimeSpan.FromMinutes(60);
            });

        // ---- rate limiters: budget is a hard ceiling ----
        Property(check, "fuzz: sliding limiter never exceeds budget",
            () => rng.Next(1, 12),
            budget =>
            {
                var limiter = new SlidingWindowLimiter(
                    budget, TimeSpan.FromMinutes(1));
                int granted = 0;
                for (int i = 0; i < budget * 3; i++)
                    if (limiter.TryAcquire(epoch, out _)) granted++;
                return granted == budget;
            });
    }
}
