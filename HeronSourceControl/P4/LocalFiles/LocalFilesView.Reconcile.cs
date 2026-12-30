using Avalonia.Controls;
using Avalonia.Layout;
using static HeronUAssetDiff.P4ChangelistSource;

namespace HeronUAssetDiff;

public sealed partial class LocalFilesView
{
    void SubmitLocal(P4LocalFile[] scope, bool checkOffline = false)
    {
        if (scope.Length == 0) return;
        if (scope.All(f => f.Open))
            SubmitRequested?.Invoke(scope.Select(f => f.Pending).ToArray(), true, 0);
        else
            _ = ReviewLocalAsync(scope, submit: true, checkOffline);
    }

    void Reconcile(P4LocalFile[] scope) => _ = ReviewLocalAsync(scope, submit: false, checkOffline: true);

    async Task ReviewLocalAsync(P4LocalFile[] scope, bool submit, bool checkOffline)
    {
        var original = workspace;
        PendingFileItem[]? next = null;
        var registered = 0;
        await RunAsync(submit ? Tr("files.reconcile.checkingSubmit") : Tr("files.reconcile.checking"), async (ws, token) =>
        {
            var opened = submit ? await OpenedInScopeAsync(ws, scope, token) : [];
            var existing = opened.ToDictionary(f => f.Path, LocalPaths);
            if (submit && scope.Any(f => !f.IsFolder && (existing.TryGetValue(f.Path, out var now)
                ? (f.Depot, f.Change, f.Action) != (now.Depot, now.Change, now.Action) : f.Open)))
                throw new IOException(Tr("files.reconcile.stateChanged"));

            // Most folder submits have opened files. Avoid walking an entire UE project
            // unless the user requested a scan or the selection has nothing opened.
            var scan = checkOffline || opened.Length == 0 ? scope : scope.Where(f => !f.IsFolder && !f.Open).ToArray();
            if (scan.Length > 0) SetMessage(Tr("files.reconcile.checking"));
            var found = scan.Length == 0 ? [] : await PreviewOfflineAsync(ws, scan, token);
            if (submit && found.Length == 0)
            {
                if (opened.Length == 0)
                {
                    SetMessage(Tr("files.reconcile.none"));
                    return null;
                }
                SetMessage(Tr("files.reconcile.checkingPending"));
                next = opened.Select(f => f.Pending).ToArray();
                return null;
            }

            var (review, picker) = await ChooseOfflineAsync(ws, scan, found, submit, opened.Length, token);
            if (review == null) return null;
            if (review.Alternative)
            {
                next = opened.Select(f => f.Pending).ToArray();
                SetMessage(Tr("files.reconcile.checkingOpened"));
                return null;
            }
            var paths = review.Files.SelectMany(f => f.Paths).ToArray();
            EnsureSaved(paths);
            var target = await picker!.ResolveAsync(ws, token);
            EnsureSaved(paths);
            SetMessage(Tr("files.reconcile.adding", Label(target)));
            await ApplyOfflineAsync(ws, review.Files, target, token);
            targetAfterRefresh = target;
            registered = review.Files.Length;
            if (submit)
            {
                // Freeze the exact reviewed set. Never expand a folder again after registration.
                var items = opened.Select(f => f.Pending).ToList();
                foreach (var f in review.Files)
                {
                    if (f.FromDepot.Length > 0) items.Add(new(target, f.FromDepot, "move/delete", 0, "", ""));
                    items.Add(new(target, f.Depot, f.Action, 0, "", ""));
                }
                next = items.ToArray();
            }
            return Tr("files.reconcile.added", registered, Label(target));
        });

        if (!disposed && workspace == original && next is { Length: > 0 })
            SubmitRequested?.Invoke(next, false, registered);
    }

    private async Task<(P4ReviewResult<P4OfflineFile>? Review, TargetPicker? Picker)> ChooseOfflineAsync(
        P4WorkspaceRecord ws, P4LocalFile[] scope, P4OfflineFile[] found, bool submit, int opened, CancellationToken token)
    {
        var useIgnoreRules = true;
        var rescanned = false;
        P4OfflineFile[] previewOnly = [];
        P4OfflineFile[] linkedDeletes = [];
        string Describe(P4OfflineFile f) => $"{Kind(f)}   {(f.FromPath.Length == 0 ? "" : Relative(ws, f.FromPath) + "  →  ")}{Relative(ws, f.Path)}";

        while (true)
        {
            var picker = new TargetPicker(this) { IsVisible = found.Length != 0 };
            var applyIgnore = new CheckBox { Content = Tr("files.reconcile.useIgnore"), IsChecked = useIgnoreRules };
            var rescan = P4FileReview.Button(Tr("files.reconcile.rescan"));
            bool CanRegister() => submit || (applyIgnore.IsChecked == true) == useIgnoreRules;
            Button? register = null;
            int selectedCount = 0;
            void UpdateRegister()
            {
                if (register != null) register.IsEnabled = selectedCount > 0 && CanRegister();
            }
            applyIgnore.IsCheckedChanged += (_, _) => UpdateRegister();
            bool rescanRequested = false;
            rescan.Click += (_, _) =>
            {
                if (TopLevel.GetTopLevel(rescan) is not Window dialog) return;
                rescanRequested = true;
                dialog.Close();
            };

            Control options = picker;
            if (!submit)
            {
                var panel = new StackPanel { Spacing = 6, Children = { P4FileReview.Line(applyIgnore, rescan) } };
                if (previewOnly.Length > 0 || linkedDeletes.Length > 0)
                {
                    var explanations = linkedDeletes.Select(f => Tr("files.reconcile.renameLinked", Describe(f)));
                    var list = new ListBox { ItemsSource = explanations.Concat(previewOnly.Select(Describe)).ToArray(), MaxHeight = 96 };
                    panel.Children.Add(new Expander { Header = Tr("files.reconcile.previewHeader"), Content = list, IsExpanded = true });
                }
                panel.Children.Add(picker);
                options = panel;
            }

            var summary = submit ? Tr("files.reconcile.foundSubmit", found.Length) : Tr("files.reconcile.previewSummary", found.Length + previewOnly.Length, found.Length);
            var detail = submit
                ? Tr("files.reconcile.submitDetail", opened)
                : Tr("files.reconcile.scanHint");
            if (rescanned && found.Length > 0) detail += Tr("files.reconcile.rescanned");
            if (found.Any(f => f.Action == "delete")) detail += Tr("files.reconcile.missingHint");
            var review = await P4FileReview.ChooseAsync(Owner, Tr("files.reconcile.title"), summary, detail, found, Describe,
                token, options, alternative: submit && opened != 0 ? Tr("files.reconcile.openedOnly") : null,
                initial: f => !rescanned && f.SelectedByDefault, category: Kind, independentAlternative: true,
                applyLabel: submit ? Tr("files.reconcile.registerAndSubmit") : null, validate: () => CanRegister() && picker.Validate(),
                selectionChanged: (selected, _, apply, _) =>
                {
                    register = apply;
                    selectedCount = selected;
                    UpdateRegister();
                });
            if (!rescanRequested) return (review, picker);

            useIgnoreRules = applyIgnore.IsChecked == true;
            rescanned = true;
            found = await PreviewOfflineAsync(ws, scope, token);
            previewOnly = [];
            linkedDeletes = [];
            if (!useIgnoreRules)
                (found, previewOnly, linkedDeletes) = CompareOfflinePreviews(found, await PreviewOfflineAsync(ws, scope, token, useIgnoreRules: false));
        }
    }

    static string Kind(P4OfflineFile file) => file.Action switch
    {
        "move/add" => Tr("common.renamed"), "add" => Tr("common.added"), "delete" => Tr("common.deleted"), _ => Tr("common.modified"),
    };
}
