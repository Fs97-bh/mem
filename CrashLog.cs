using System.Text;

namespace Mem;

/// <summary>
/// Local crash log at %LocalAppData%\Mem\crash-log.txt. Records the
/// exception type, message, and stack so a failure is diagnosable
/// instead of silent. Never records secrets, commands, or file
/// contents — only the exception itself.
/// </summary>
internal static class CrashLog
{
    private static readonly object Gate = new();

    public static string FilePath =>
        Path.Combine(AppSettings.DataDir, "crash-log.txt");

    public static void Write(string source, Exception exception)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDir);
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTimeOffset.Now:o}] {source}: " +
                          $"{exception.GetType().FullName}: {exception.Message}");
            if (exception.StackTrace is { } stack)
                sb.AppendLine(stack);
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
    }
}
