using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using static HeronUAssetDiff.P4FileReview;

namespace HeronUAssetDiff;

internal static class P4CheckoutDialog
{
    internal static async Task<bool> ShowAsync(Control parent, string root, P4WorkspaceConnection? connection, string depot,
        bool allowCheckout = false)
    {
        if (TopLevel.GetTopLevel(parent) is not Window owner) return false;
        using var lifetime = new CancellationTokenSource();
        var title = new TextBlock
        {
            Text = P4ChangelistSource.DisplayPath(Path.GetFileName(depot)),
            FontSize = 16, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var path = new TextBlock { Text = P4ChangelistSource.DisplayPath(depot), TextTrimming = TextTrimming.PrefixCharacterEllipsis };
        path.Classes.Add("textMeta");
        ToolTip.SetTip(path, depot);
        var hint = Note("正在查看签出情况…");
        var entries = new StackPanel { Spacing = 9 };
        var cancel = Button("关闭");
        var copy = Button("复制签出信息");
        var refresh = Button("刷新");
        var checkout = Button("签出到我的工作区…", true);
        checkout.IsVisible = allowCheckout;
        checkout.IsEnabled = false;
        var actions = Line(copy, refresh, cancel, checkout);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var area = new Grid { Margin = new Thickness(18), RowDefinitions = new("Auto,Auto,Auto,*,Auto"), RowSpacing = 9 };
        void Add(Control control, int row)
        {
            Grid.SetRow(control, row);
            area.Children.Add(control);
        }
        Add(title, 0);
        Add(path, 1);
        Add(hint, 2);
        Add(new ScrollViewer { Content = entries }, 3);
        Add(actions, 4);
        var dialog = Dialog("签出人和锁", area, 686, 390);
        var text = "";
        var token = lifetime.Token;
        async Task LoadAsync()
        {
            refresh.IsEnabled = copy.IsEnabled = checkout.IsEnabled = false;
            entries.Children.Clear();
            hint.Text = "正在查看签出情况…";
            try
            {
                var checkouts = await P4ChangelistSource.ReadCheckoutsAsync(root, connection, depot, token);
                if (token.IsCancellationRequested) return;
                hint.Text = checkouts.Length == 0 ? "当前没有人签出此文件。" :
                    checkouts.Any(f => f.Exclusive && !f.Here) ? "其他工作区独占了这个文件。等对方提交或还原，再刷新查看。" :
                    checkouts.Any(f => f.SubmitLock && !f.Here) ? "其他工作区锁定了提交。普通文件仍可签出，提交前需等对方释放锁。" :
                    checkouts.Any(f => f.Exclusive) ? "当前工作区独占签出，其他人暂时不能签出。" :
                    $"{checkouts.Length} 个工作区已签出。多人同时修改时，提交前可能需要合并。";
                var lines = new List<string>();
                foreach (var item in checkouts)
                {
                    var change = item.Change == "default" ? item.Change : $"CL {item.Change}";
                    var status = item.Exclusive ? "独占签出" : item.SubmitLock ? "锁定提交" : "普通签出";
                    var action = item.Action switch
                    {
                        "edit" => "编辑", "add" => "新增", "delete" => "删除", "move/add" => "新名",
                        "move/delete" => "原名", "integrate" => "合入", _ => item.Action,
                    };
                    var who = $"{item.User}  ·  {item.Client}" + (item.Here ? "  ·  当前工作区" : "");
                    var info = $"{status}   ·   {action}   ·   {change}" + (item.Revision.Length == 0 ? "" : $"   ·   #{item.Revision}");
                    var person = Note(who);
                    person.FontWeight = FontWeight.SemiBold;
                    var detail = Note(info);
                    detail.Classes.Add("textMeta");
                    entries.Children.Add(new StackPanel { Spacing = 3, Children = { person, detail } });
                    lines.Add($"{item.User}@{item.Client}  {info}");
                }
                text = depot + Environment.NewLine + string.Join(Environment.NewLine, lines);
                copy.IsEnabled = checkouts.Length != 0;
                checkout.IsEnabled = allowCheckout && !checkouts.Any(f => f.Here || f.Exclusive);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { if (!token.IsCancellationRequested) hint.Text = error.GetBaseException().Message; }
            finally { if (!token.IsCancellationRequested) refresh.IsEnabled = true; }
        }
        copy.Click += (_, _) => _ = P4ListMenu.CopyAsync(dialog, text, message => copy.Content = message);
        checkout.Click += (_, _) => dialog.Close(true);
        refresh.Click += (_, _) => _ = LoadAsync();
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key != Key.F5 || !refresh.IsEnabled) return;
            e.Handled = true;
            _ = LoadAsync();
        };
        dialog.Opened += (_, _) => _ = LoadAsync();
        dialog.Closed += (_, _) => lifetime.Cancel();
        return await P4FileReview.ShowAsync<bool>(owner, dialog, cancel, CancellationToken.None);
    }
}
