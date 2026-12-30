namespace HeronUAssetDiff;

internal enum P4LoginProblem { None, Required, Expired }

public sealed partial class P4ChangelistSource
{
    internal static event Action<string, P4WorkspaceConnection, P4LoginProblem>? LoginRequired;

    internal static P4LoginProblem ClassifyLoginProblem(string detail)
    {
        if (detail.Contains("session has expired", StringComparison.OrdinalIgnoreCase)) return P4LoginProblem.Expired;
        return detail.Contains("Perforce password (P4PASSWD)", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("please login", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("not logged in", StringComparison.OrdinalIgnoreCase) ? P4LoginProblem.Required : P4LoginProblem.None;
    }

    internal static P4LoginProblem ReadLoginProblem(int exitCode, string output, string error, bool tagged)
    {
        var problem = exitCode == 0 ? P4LoginProblem.None : ClassifyLoginProblem(error);
        if (!tagged) return problem != P4LoginProblem.None || exitCode == 0 ? problem : ClassifyLoginProblem(output);
        using var lines = new StringReader(output);
        while (lines.ReadLine() is { } line)
        {
            if (ClassifyLoginProblem(line) == P4LoginProblem.None) continue;
            if (!line.StartsWith('{'))
            {
                if (exitCode != 0) return ClassifyLoginProblem(line);
                continue;
            }
            Dictionary<string, string> row;
            try { row = ReadRecord(line); }
            catch (System.Text.Json.JsonException) { continue; }
            catch (IOException) { continue; }
            if (int.TryParse(Value(row, "severity"), out var severity) && severity >= 3)
            {
                var taggedProblem = ClassifyLoginProblem(Value(row, "data"));
                if (taggedProblem != P4LoginProblem.None) return taggedProblem;
            }
        }
        return problem;
    }

    internal static async Task<P4LoginProblem> InspectWorkspaceLoginAsync(string root, P4WorkspaceConnection connection,
        CancellationToken token)
    {
        var result = await RunAsync(root, ["-ztag", "-Mj", "login", "-s"], WorkspaceTimeout, token,
            connection: connection, reportAuthentication: false).ConfigureAwait(false);
        var problem = ReadLoginProblem(result.ExitCode, result.Output, result.Error, tagged: true);
        if (problem != P4LoginProblem.None) return problem;
        var rows = ReadTagged(result.Output);
        if (result.ExitCode != 0 || !rows.Any(row => string.Equals(Value(row, "User"), connection.User, StringComparison.Ordinal)))
            throw new IOException(Tr("workspace.cannotCheckLogin"));
        return P4LoginProblem.None;
    }

    internal static async Task SignInWorkspaceAsync(string root, P4WorkspaceConnection connection, string password,
        CancellationToken token)
    {
        if (password.Length == 0 || password.Contains('\r') || password.Contains('\n'))
            throw new ArgumentException(Tr("workspace.passwordSingleLine"));
        // No password on the command line, in settings, or in error output. P4V handles interactive SSO.
        var result = await RunAsync(root, ["login"], TimeSpan.FromSeconds(30), token, password + "\n", connection,
            reportAuthentication: false).ConfigureAwait(false);
        if (result.ExitCode != 0 || await InspectWorkspaceLoginAsync(root, connection, token).ConfigureAwait(false) != P4LoginProblem.None)
            throw new IOException(Tr("workspace.loginFailed"));
    }
}
