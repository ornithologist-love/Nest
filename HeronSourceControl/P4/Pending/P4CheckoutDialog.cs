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
        var hint = Note(Tr("pending.checkingCheckouts"));
        var entries = new StackPanel { Spacing = 9 };
        var cancel = Button(Tr("common.close"));
        var copy = Button(Tr("pending.copyCheckoutInfo"));
        var refresh = Button(Tr("common.refresh"));
        var checkout = Button(Tr("pending.checkoutToWorkspace"), true);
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
        var dialog = Dialog(Tr("pending.checkoutsAndLocks"), area, 686, 390);
        var text = "";
        var token = lifetime.Token;
        async Task LoadAsync()
        {
            refresh.IsEnabled = copy.IsEnabled = checkout.IsEnabled = false;
            entries.Children.Clear();
            hint.Text = Tr("pending.checkingCheckouts");
            try
            {
                var checkouts = await P4ChangelistSource.ReadCheckoutsAsync(root, connection, depot, token);
                if (token.IsCancellationRequested) return;
                hint.Text = checkouts.Length == 0 ? Tr("pending.nobodyHasCheckout") :
                    checkouts.Any(f => f.Exclusive && !f.Here) ? Tr("pending.exclusiveElsewhere") :
                    checkouts.Any(f => f.SubmitLock && !f.Here) ? Tr("pending.submitLockElsewhere") :
                    checkouts.Any(f => f.Exclusive) ? Tr("pending.exclusiveHere") :
                    Tr("pending.workspacesCheckedOut", checkouts.Length);
                var lines = new List<string>();
                foreach (var item in checkouts)
                {
                    var change = item.Change == "default" ? item.Change : $"CL {item.Change}";
                    var status = item.Exclusive ? Tr("common.exclusiveCheckout") : item.SubmitLock ? Tr("common.lock") : Tr("pending.ordinaryCheckout");
                    var action = item.Action switch
                    {
                        "edit" => Tr("common.edited"), "add" => Tr("common.added"), "delete" => Tr("common.deleted"), "move/add" => Tr("common.newName"),
                        "move/delete" => Tr("common.oldName"), "integrate" => Tr("common.integrated"), _ => item.Action,
                    };
                    var who = $"{item.User}  ·  {item.Client}" + (item.Here ? Tr("pending.currentWorkspaceSuffix") : "");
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
