namespace GitDeck.AI;

internal static class CredentialStore
{
    // Windows Credential Manager. Unix sessions may use an environment key or a key entered for this process.
    static readonly Dictionary<string, string?> Session = new();
    public static string? Read(string account)
    {
        if (OperatingSystem.IsWindows()) return WindowsVault.Read(account);
        if (Session.TryGetValue(account, out var value)) return value;
        return Environment.GetEnvironmentVariable("GITDECK_" + account.ToUpperInvariant() + "_API_KEY");
    }
    public static bool Write(string account, string? value)
    {
        if (OperatingSystem.IsWindows()) return WindowsVault.Write(account, value);
        Session[account] = Empty(value);
        return true;
    }
}
