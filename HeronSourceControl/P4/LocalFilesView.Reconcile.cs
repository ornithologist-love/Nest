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
        await RunAsync(submit ? "正在检查所选范围的待提交文件…" : "正在检查离线新增、修改、删除和改名…", async (ws, token) =>
        {
            var opened = submit ? await OpenedInScopeAsync(ws, scope, token) : [];
            var existing = opened.ToDictionary(f => f.Path, LocalPaths);
            if (submit && scope.Any(f => !f.IsFolder && (existing.TryGetValue(f.Path, out var now)
                ? (f.Depot, f.Change, f.Action) != (now.Depot, now.Change, now.Action) : f.Open)))
                throw new IOException("文件签出状态已变化，请刷新后重新选择。");

            // Most folder submits have opened files. Avoid walking an entire UE project
            // unless the user requested a scan or the selection has nothing opened.
            var scan = checkOffline || opened.Length == 0 ? scope : scope.Where(f => !f.IsFolder && !f.Open).ToArray();
            if (scan.Length > 0) SetMessage("正在检查离线新增、修改、删除和改名…");
            var found = scan.Length == 0 ? [] : await PreviewOfflineAsync(ws, scan, token);
            if (submit && found.Length == 0)
            {
                if (opened.Length == 0)
                {
                    SetMessage("此范围没有签出或可登记的改动。请检查是否保存到当前工作区或被 P4IGNORE 忽略。");
                    return null;
                }
                SetMessage("正在核对待提交文件…");
                next = opened.Select(f => f.Pending).ToArray();
                return null;
            }

            var (review, picker) = await ChooseOfflineAsync(ws, scan, found, submit, opened.Length, token);
            if (review == null) return null;
            if (review.Alternative)
            {
                next = opened.Select(f => f.Pending).ToArray();
                SetMessage("正在核对已签出文件…");
                return null;
            }
            var paths = review.Files.SelectMany(f => f.Paths).ToArray();
            EnsureSaved(paths);
            var target = await picker!.ResolveAsync(ws, token);
            EnsureSaved(paths);
            SetMessage($"正在将勾选的改动加入 {Label(target)}…");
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
            return $"已将 {registered} 项离线改动加入 {Label(target)}。";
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
            var applyIgnore = new CheckBox { Content = "使用忽略规则 (P4IGNORE)", IsChecked = useIgnoreRules };
            var rescan = P4FileReview.Button("重新扫描");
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
                    var explanations = linkedDeletes.Select(f => $"{Describe(f)} · 已识别为改名，随新路径一起处理");
                    var list = new ListBox { ItemsSource = explanations.Concat(previewOnly.Select(Describe)).ToArray(), MaxHeight = 96 };
                    panel.Children.Add(new Expander { Header = "关闭规则后的变动说明（仅预览）", Content = list, IsExpanded = true });
                }
                panel.Children.Add(picker);
                options = panel;
            }

            var summary = submit ? $"发现 {found.Length} 项离线改动" : $"离线改动预览：{found.Length + previewOnly.Length} 项，其中 {found.Length} 项可登记";
            var detail = submit
                ? $"已签出 {opened} 个文件。勾选的离线改动会先加入待提交单，再一起核对。取消下一步仍保留登记。"
                : "切换忽略规则后点「重新扫描」。扫描不会改动本地文件，关闭规则后多出的项仅供查看，不会登记。";
            if (rescanned && found.Length > 0) detail += "重新扫描已清空勾选，请重新选择。";
            if (found.Any(f => f.Action == "delete")) detail += "缺失文件默认不勾选。要恢复文件，请取消后选“补回缺失文件”。";
            var review = await P4FileReview.ChooseAsync(Owner, "登记离线改动", summary, detail, found, Describe,
                token, options, alternative: submit && opened != 0 ? "仅核对已签出" : null,
                initial: f => !rescanned && f.SelectedByDefault, category: Kind, independentAlternative: true,
                applyLabel: submit ? "登记并核对提交…" : null, validate: () => CanRegister() && picker.Validate(),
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
        "move/add" => "改名", "add" => "新增", "delete" => "删除", _ => "修改",
    };
}
