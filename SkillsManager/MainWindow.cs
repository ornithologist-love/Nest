using Avalonia.Controls;
using Heron.ClientFramework.Shell;

namespace SkillsManager;

internal sealed class MainWindow : ShellWindow
{
    private readonly SkillsWorkbench workbench = new(embeddedChrome: false);
    private bool confirmedClose;

    public MainWindow()
    {
        Title = L10n.Tr("app.windowTitle");
        Width = 1180;
        Height = 780;
        MinWidth = 780;
        MinHeight = 500;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowThemeButton = true;

        TitleContent = workbench.CreateStandaloneTitleContent(includeBadge: TitleIcon is null);
        TitleBarActions = workbench.CreateStandaloneTitleActions();
        FooterContent = workbench.FooterLeading;
        FooterTrailingContent = workbench.FooterTrailing;
        OverlayContent = workbench.ToastOverlay;
        PageContent = workbench;

        Opened += async (_, _) => await workbench.RefreshAsync();
        Closing += async (_, args) =>
        {
            workbench.PersistState();
            if (confirmedClose || (!workbench.IsBusy && !workbench.HasUnsavedDrafts)) return;
            args.Cancel = true;
            if (workbench.IsBusy) return;
            if (await workbench.ConfirmCloseAsync())
            {
                confirmedClose = true;
                Close();
            }
        };
    }
}
