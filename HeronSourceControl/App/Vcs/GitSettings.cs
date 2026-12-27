namespace GitDeck.Vcs;

/// Git 相关设置（与 mac 端 GitSettings 一致）。
public static class GitSettings
{
    private const string PathKey = "git.executable";
    private const string UpdateMethodKey = "update.method";
    private const string ShowUpdateDialogKey = "update.showDialog";

    /// 指定的 git 可执行文件；为空时自动查找。
    public static string? ExecutablePath
    {
        get => Settings.GetString(PathKey) is { Length: > 0 } path ? path : null;
        set
        {
            Settings.Set(PathKey, value ?? "");
            Apply();
        }
    }

    /// 把设置传给核心（启动时与修改后调用）；只影响之后打开的仓库。
    public static void Apply() => CoreApi.SetGitExecutable(ExecutablePath);

    public static UpdateMethod UpdateMethod
    {
        get => Settings.GetString(UpdateMethodKey) == "rebase" ? UpdateMethod.Rebase : UpdateMethod.Merge;
        set => Settings.Set(UpdateMethodKey, value == UpdateMethod.Rebase ? "rebase" : "merge");
    }

    /// Update Project 时是否显示选择更新方式的对话框（IDEA 的 “Don't show again”）。
    public static bool ShowUpdateDialog
    {
        get => Settings.GetBool(ShowUpdateDialogKey, true);
        set => Settings.Set(ShowUpdateDialogKey, value);
    }
}
