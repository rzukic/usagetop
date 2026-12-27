namespace AiUsage.Data;

/// <summary>
/// Where the app keeps its state: one folder under %APPDATA% on Windows, and
/// under the XDG config folder (~/.config) on Linux, named as the app is there.
/// </summary>
public static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        OperatingSystem.IsLinux() ? "usagetop" : "AiUsage");

    public static string Credentials => Path.Combine(Root, "credentials.json");

    public static string History => Path.Combine(Root, "history.json");

    public static string Snapshot => Path.Combine(Root, "snapshot.json");

    /// <summary>Up to when which server knows this machine's tokens.</summary>
    public static string Tokens => Path.Combine(Root, "tokens.json");

    public static string Log => Path.Combine(Root, "ai-usage.log");

    public static void Ensure() => Directory.CreateDirectory(Root);
}
