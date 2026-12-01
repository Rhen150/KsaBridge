namespace KsaBridge;

/// <summary>The mod's log: My Games/Kitten Space Agency/logs/KsaBridge.log, one line per event.</summary>
internal static class Log
{
    private static readonly object Gate = new();
    internal static readonly string FilePath = Path.Combine(Paths.UserDir, "logs", "KsaBridge.log");

    public static void Info(string m) => Write("info", m);
    public static void Error(string m) => Write("ERROR", m);

    private static void Write(string level, string m)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, $"{DateTime.Now:HH:mm:ss.fff} {level} {m}{Environment.NewLine}");
            }
        }
        catch
        {
            // A log that cannot write must not take the game down.
        }
    }
}

/// <summary>Where things are: the game's user folder and the bridge's command and answer folders.</summary>
internal static class Paths
{
    /// <summary>%USERPROFILE%\Documents\My Games\Kitten Space Agency (KSA_USER_DIR overrides it, as in the deploy scripts).</summary>
    public static readonly string UserDir = Environment.GetEnvironmentVariable("KSA_USER_DIR") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Kitten Space Agency");

    /// <summary>logs\bridge\KsaBridge: in\ (commands), out\ (answers), heartbeat.json. The MCP server uses the same folder.</summary>
    public static readonly string BridgeDir = Path.Combine(UserDir, "logs", "bridge", "KsaBridge");
    public static readonly string InDir = Path.Combine(BridgeDir, "in");
    public static readonly string OutDir = Path.Combine(BridgeDir, "out");
    public static readonly string ScreenshotDir = Path.Combine(UserDir, "exports", "screenshots");
    public static readonly string LogsDir = Path.Combine(UserDir, "logs");
}
