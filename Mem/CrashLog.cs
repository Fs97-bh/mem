using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Mem;

/// <summary>
/// Local crash log at %LocalAppData%\Mem\crash-log.txt. Records the
/// exception type, message, and stack so a failure is diagnosable
/// instead of silent. Never records secrets, commands, or file
/// contents — only the exception itself.
///
/// Item 45 — every run carries a short correlation id and every crash
/// its own id, so a crash line, the dialog the owner saw, and a
/// diagnostics bundle from the same run can be matched up.
/// Item 46 — optional minidump, off by default and enabled only from
/// Settings after a privacy warning: a dump can contain memory
/// contents. Dumps stay local and are pruned after 30 days (item 49).
/// </summary>
internal static class CrashLog
{
    private static readonly object Gate = new();

    /// <summary>Correlation id for this run of Mem (item 45).</summary>
    public static string CorrelationId { get; } =
        Guid.NewGuid().ToString("N")[..8];

    /// <summary>Set from Settings; default off (item 46).</summary>
    public static bool MinidumpEnabled { get; set; }

    public static string FilePath =>
        Path.Combine(AppSettings.DataDir, "crash-log.txt");

    /// <summary>Writes the crash entry and returns its crash id.</summary>
    public static string Write(string source, Exception exception)
    {
        string crashId = Guid.NewGuid().ToString("N")[..8];
        LocalCounters.Crash();
        try
        {
            Directory.CreateDirectory(AppSettings.DataDir);
            var sb = new StringBuilder();
            sb.AppendLine(CultureInfo.InvariantCulture, $"[{DateTimeOffset.Now:o}] run={CorrelationId} " +
                          $"crash={crashId} {source}: " +
                          $"{exception.GetType().FullName}: {exception.Message}");
            if (exception.StackTrace is { } stack)
                sb.AppendLine(stack);
            if (MinidumpEnabled)
            {
                string? dump = TryWriteMinidump(crashId);
                sb.AppendLine(dump is not null
                    ? $"minidump: {Path.GetFileName(dump)}"
                    : "minidump: failed to write");
            }
            sb.AppendLine();
            lock (Gate)
            {
                // Keep it bounded: rotate once past ~1 MB.
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 1024 * 1024)
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                File.AppendAllText(FilePath, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // Crash logging must never crash the app itself.
        }
        return crashId;
    }

    // MiniDumpWriteDump (dbghelp). MiniDumpNormal keeps the dump small
    // and limits memory exposure versus fuller dump types.
    private const int MiniDumpNormal = 0x00000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct MiniDumpExceptionInformation
    {
        public uint ThreadId;
        public IntPtr ExceptionPointers;
        public int ClientPointers;
    }

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        IntPtr process, uint processId, IntPtr file, int dumpType,
        ref MiniDumpExceptionInformation exceptionParam,
        IntPtr userStreamParam, IntPtr callbackParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static string? TryWriteMinidump(string crashId)
    {
        try
        {
            string path = Path.Combine(AppSettings.DataDir,
                $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{crashId}.dmp");
            using var stream = new FileStream(path, FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            var info = new MiniDumpExceptionInformation
            {
                ThreadId = GetCurrentThreadId(),
                ExceptionPointers = IntPtr.Zero,
                ClientPointers = 0
            };
            using var process = Process.GetCurrentProcess();
            bool ok = MiniDumpWriteDump(process.Handle,
                (uint)process.Id, stream.SafeFileHandle.DangerousGetHandle(),
                MiniDumpNormal, ref info, IntPtr.Zero, IntPtr.Zero);
            return ok ? path : null;
        }
        catch
        {
            return null;
        }
    }
}
