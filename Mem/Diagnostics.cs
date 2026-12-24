using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Mem;

/// <summary>
/// Item 47 — local-only counters. No telemetry: nothing leaves the PC,
/// nothing is persisted except inside a diagnostics bundle the owner
/// explicitly creates. These are also the measurement base item 29
/// (GC tuning) requires before any tuning change is justified.
/// </summary>
internal static class LocalCounters
{
    private static long _auditWrites;
    private static long _auditWriteFailures;
    private static long _crashes;
    private static long _webProcessFailures;
    private static long _navigations;
    private static long _downloads;
    private static long _notifications;
    private static long _layoutPasses;
    private static long _layoutSkipped;

    public static void AuditWrite() => Interlocked.Increment(ref _auditWrites);
    public static void AuditWriteFailure() =>
        Interlocked.Increment(ref _auditWriteFailures);
    public static void Crash() => Interlocked.Increment(ref _crashes);
    public static void WebProcessFailure() =>
        Interlocked.Increment(ref _webProcessFailures);
    public static void Navigation() => Interlocked.Increment(ref _navigations);
    public static void Download() => Interlocked.Increment(ref _downloads);
    public static void Notification() =>
        Interlocked.Increment(ref _notifications);
    public static void LayoutPass() => Interlocked.Increment(ref _layoutPasses);
    public static void LayoutSkipped() =>
        Interlocked.Increment(ref _layoutSkipped);

    public static List<string> Snapshot()
    {
        var gc = GC.GetGCMemoryInfo();
        return new List<string>
        {
            $"auditWrites: {Interlocked.Read(ref _auditWrites)}",
            $"auditWriteFailures: {Interlocked.Read(ref _auditWriteFailures)}",
            $"crashesThisRun: {Interlocked.Read(ref _crashes)}",
            $"webProcessFailures: {Interlocked.Read(ref _webProcessFailures)}",
            $"navigations: {Interlocked.Read(ref _navigations)}",
            $"downloads: {Interlocked.Read(ref _downloads)}",
            $"webNotifications: {Interlocked.Read(ref _notifications)}",
            $"layoutPasses: {Interlocked.Read(ref _layoutPasses)}",
            $"layoutPassesSkippedByGate: {Interlocked.Read(ref _layoutSkipped)}",
            $"gcHeapBytes: {gc.HeapSizeBytes}",
            $"gcFragmentedBytes: {gc.FragmentedBytes}",
            $"gcCollections gen0/1/2: {GC.CollectionCount(0)}/" +
                $"{GC.CollectionCount(1)}/{GC.CollectionCount(2)}",
            $"workingSetBytes: {Environment.WorkingSet}",
        };
    }
}

/// <summary>
/// Item 49 — inventory of everything Mem stores locally, with the
/// retention rule for each item, and a pruner that enforces only the
/// safe rules (stale temp files, old diagnostics bundles, old crash
/// dumps). Audit/settings/browser profile are never auto-deleted:
/// evidence and sign-in are the owner's to remove (Settings offers
/// graded clearing for the browser profile, item 39).
/// </summary>
internal static class LocalDataInventory
{
    public sealed record Entry(string Name, string Retention);

    public static readonly Entry[] Known =
    {
        new("settings.json (+ settings.bak.json)",
            "kept; atomic replace, backup mirrors primary"),
        new("audit-log.jsonl (+ audit-log.old.jsonl)",
            "rotates at 10 MB keeping one old file; never auto-deleted"),
        new("crash-log.txt (+ .old)",
            "rotates at 1 MB keeping one old file"),
        new("crash-*.dmp",
            "only when minidump opt-in is on; pruned after 30 days"),
        new("diagnostics/*.zip",
            "created only by the owner; pruned after 30 days"),
        new("WebView2/ (browser profile)",
            "kept; graded clearing in Settings (cache/site data/" +
            "sign-out/profile reset)"),
        new("*.tmp",
            "transient; stale leftovers pruned at startup"),
    };

    public static List<string> Describe()
    {
        var lines = new List<string>();
        foreach (var entry in Known)
            lines.Add($"{entry.Name} — {entry.Retention}");
        lines.Add("");
        try
        {
            foreach (string path in Directory.EnumerateFiles(
                         AppSettings.DataDir))
            {
                var info = new FileInfo(path);
                lines.Add($"{info.Name}: {info.Length} bytes, " +
                          $"modified {info.LastWriteTime:yyyy-MM-dd HH:mm}");
            }
            string web = Path.Combine(AppSettings.DataDir, "WebView2");
            if (Directory.Exists(web))
            {
                long bytes = Directory
                    .EnumerateFiles(web, "*", SearchOption.AllDirectories)
                    .Sum(p => new FileInfo(p).Length);
                lines.Add($"WebView2 profile: {bytes} bytes total");
            }
        }
        catch (Exception ex)
        {
            lines.Add($"(inventory incomplete: {ex.GetType().Name})");
        }
        return lines;
    }

    /// <summary>Enforces the safe retention rules. Best-effort: a file
    /// that cannot be deleted is left for next time, never an error.</summary>
    public static void PruneExpired()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-30);
            foreach (string pattern in new[] { "crash-*.dmp" })
            {
                foreach (string path in Directory.EnumerateFiles(
                             AppSettings.DataDir, pattern))
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                        TryDelete(path);
                }
            }
            string diag = Path.Combine(AppSettings.DataDir, "diagnostics");
            if (Directory.Exists(diag))
            {
                foreach (string path in Directory.EnumerateFiles(diag))
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                        TryDelete(path);
                }
            }
            // Stale atomic-write leftovers from a crash mid-save.
            foreach (string path in Directory.EnumerateFiles(
                         AppSettings.DataDir, "*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(path) <
                    DateTime.UtcNow.AddHours(-1))
                    TryDelete(path);
            }
        }
        catch
        {
            // Retention must never block startup.
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* leave it */ }
    }
}

/// <summary>
/// Item 42 — one-button local diagnostics bundle: a zip under
/// %LocalAppData%\Mem\diagnostics with versions, settings shape (no
/// URLs, no folder paths, no secrets), audit-chain verdict, recent
/// audit/crash tails, counters, accessibility snapshot, target-size
/// audit and the data inventory. Created only on the owner's click;
/// Mem never sends it anywhere.
/// </summary>
internal static class DiagnosticsBundle
{
    public static string Create(
        AppSettings settings, AuditLog audit, string? runtimeVersion,
        string webProcessSummary, List<string> targetAudit)
    {
        string dir = Path.Combine(AppSettings.DataDir, "diagnostics");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir,
            $"mem-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

        var summary = new StringBuilder();
        summary.AppendLine(CultureInfo.InvariantCulture, $"Mem {MainForm.AppVersion}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"Created: {DateTimeOffset.Now:o}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"CorrelationId: {CrashLog.CorrelationId}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"OS: {Environment.OSVersion}");
        summary.AppendLine(CultureInfo.InvariantCulture, $".NET: {Environment.Version}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"WebView2 Runtime: {runtimeVersion ?? "unknown"}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"64-bit process: {Environment.Is64BitProcess}");
        summary.AppendLine();
        summary.AppendLine("Settings (shape only, no paths or URLs):");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  schemaVersion: {settings.SchemaVersion}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  reduceConfirmations: {settings.ReduceConfirmations}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  startWithWindows: {settings.StartWithWindows}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  alwaysOnTop: {settings.AlwaysOnTop}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  interfaceFontSize: {settings.InterfaceFontSize}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  chatZoom: {settings.Zoom}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  deferWebViewWhenMinimized: {settings.DeferWebViewWhenMinimized}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  passwordAutosave: {settings.PasswordAutosave}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  generalAutofill: {settings.GeneralAutofill}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  notificationsToTray: {settings.NotificationsToTray}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  enhancedSecurityMode: {settings.EnhancedSecurityMode}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  crashMinidump: {settings.CrashMinidump}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  downloadFolderCustom: {settings.DownloadFolder is not null}");
        summary.AppendLine(CultureInfo.InvariantCulture, $"  lastPageSaved: {settings.LastUrl is not null}");
        summary.AppendLine();
        var (chainOk, chainCount, chainBad) = audit.VerifyChain();
        string chainState = chainOk ? "OK" : "BROKEN";
        string chainBadText = chainBad is { } bad
            ? $", first bad: {bad}" : "";
        summary.AppendLine(CultureInfo.InvariantCulture,
            $"Audit hash chain: {chainState} ({chainCount} chained entries{chainBadText})");
        summary.AppendLine(CultureInfo.InvariantCulture, $"Audit healthy: {audit.Healthy}");
        summary.AppendLine();
        summary.AppendLine("WebView2 processes:");
        summary.AppendLine(webProcessSummary);
        summary.AppendLine();
        summary.AppendLine("Counters (local only, item 47):");
        foreach (string line in LocalCounters.Snapshot())
            summary.AppendLine("  " + line);
        summary.AppendLine();
        summary.AppendLine("Windows accessibility snapshot (item 17):");
        foreach (string line in WindowsAccessibility.Snapshot())
            summary.AppendLine("  " + line);
        summary.AppendLine();
        summary.AppendLine("Target-size audit (item 13):");
        foreach (string line in targetAudit)
            summary.AppendLine("  " + line);
        summary.AppendLine();
        summary.AppendLine("Local data inventory + retention (item 49):");
        foreach (string line in LocalDataInventory.Describe())
            summary.AppendLine("  " + line);

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        AddText(zip, "summary.txt", summary.ToString());
        AddText(zip, "audit-tail.txt",
            string.Join("\r\n", audit.ReadRecentText(200)));
        AddText(zip, "crash-tail.txt", Tail(CrashLog.FilePath, 200));
        return path;
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(text);
    }

    private static string Tail(string path, int lines)
    {
        try
        {
            if (!File.Exists(path)) return "(none)";
            return string.Join("\r\n",
                File.ReadLines(path).TakeLast(lines));
        }
        catch
        {
            return "(unreadable)";
        }
    }
}
