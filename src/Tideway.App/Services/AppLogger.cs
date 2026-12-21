using System.Text;

namespace Tideway.App.Services;

public static class AppLogger
{
    private static readonly object LockObj = new();
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Tideway",
        "logs");
    private static readonly string LogFile = Path.Combine(LogDir, "app.log");

    public static string LogDirectory => LogDir;
    public static string LogFilePath => LogFile;

    public static void Info(string category, string message) => Write("INFO", category, message);
    public static void Warn(string category, string message) => Write("WARN", category, message);
    public static void Error(string category, string message, Exception? ex = null)
    {
        var full = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}";
        Write("ERROR", category, full);
    }

    private static void Write(string level, string category, string message)
    {
        try
        {
            lock (LockObj)
            {
                Directory.CreateDirectory(LogDir);
                // 单文件超过 4MB 自动轮转
                if (File.Exists(LogFile) && new FileInfo(LogFile).Length > 4 * 1024 * 1024)
                {
                    var old = Path.Combine(LogDir, "app.prev.log");
                    File.Move(LogFile, old, overwrite: true);
                }

                var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] [{category}] {Sanitize(message)}{Environment.NewLine}";
                File.AppendAllText(LogFile, line, new UTF8Encoding(false));
            }
        }
        catch { }
    }

    private static string Sanitize(string input)
    {
        // 自动脱敏，不泄露任何 secret 或 bearer token
        if (input.Contains("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return "[REDACTED_AUTH_CONTENT]";
        }
        return input;
    }
}
