namespace TeamsFast.App.Services;

/// <summary>Filesystem layout. All user data lives under the current Windows user's profile.</summary>
public static class AppPaths
{
    public static string LocalRoot { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeamsFast");

    public static string RoamingRoot { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TeamsFast");

    public static string Logs => Path.Combine(LocalRoot, "logs");

    public static string TokenCache => Path.Combine(LocalRoot, "msal");

    public static string Accounts => Path.Combine(LocalRoot, "accounts");

    public static string SettingsFile => Path.Combine(RoamingRoot, "settings.json");

    public static string ExeDirectory => AppContext.BaseDirectory;

    public static string IconIco => Path.Combine(ExeDirectory, "Assets", "app.ico");

    public static string IconPng => Path.Combine(ExeDirectory, "Assets", "app.png");

    public static string AccountDirectory(string accountKey) => Path.Combine(Accounts, accountKey);

    public static IReadOnlyList<string> EnvFiles =>
    [
        Path.Combine(ExeDirectory, ".env"),
        Path.Combine(RoamingRoot, ".env"),
    ];
}
