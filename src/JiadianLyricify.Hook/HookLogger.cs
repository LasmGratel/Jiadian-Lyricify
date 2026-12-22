namespace JiadianLyricify.Hook;

internal static class HookLogger
{
    private static readonly object LockObj = new();
    private static string _logPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "jiadian-lyricify",
        "hook.log");

    public static string LogPath => _logPath;

    public static void Configure(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (LockObj)
        {
            _logPath = path;
            string? dir = Path.GetDirectoryName(Path.GetFullPath(_logPath));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    private static void Write(string level, string message)
    {
        try
        {
            lock (LockObj)
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(_logPath));
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message}{Environment.NewLine}";
                File.AppendAllText(_logPath, line);
            }
        }
        catch
        {
            // Never crash host application due to logging
        }
    }
}
